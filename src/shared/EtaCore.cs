using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

namespace AntigravityTaskEta
{
    public static class AtomicFileStore
    {
        public const string EngineVersion = "2.0.0";

        public static string BuildMutexName(string targetPath)
        {
            string norm = (targetPath ?? "default").ToLowerInvariant().Replace('\\', '/');
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(norm));
                var sb = new StringBuilder("Local\\AgyTaskEtaV2_");
                for (int i = 0; i < 10; i++) sb.Append(hash[i].ToString("x2"));
                return sb.ToString();
            }
        }

        public static void WithFileLock(string targetPath, int timeoutMs, Action action)
        {
            string mutexName = BuildMutexName(targetPath);
            using (var mutex = new Mutex(false, mutexName))
            {
                bool acquired = false;
                try
                {
                    try
                    {
                        acquired = mutex.WaitOne(timeoutMs);
                    }
                    catch (AbandonedMutexException)
                    {
                        acquired = true;
                    }
                    action();
                }
                finally
                {
                    if (acquired)
                    {
                        try { mutex.ReleaseMutex(); } catch { }
                    }
                }
            }
        }

        public static Dictionary<string, object> ReadJsonSafe(string path, JavaScriptSerializer serializer)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
                return new Dictionary<string, object>();
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var sr = new StreamReader(fs, Encoding.UTF8))
                    {
                        string raw = sr.ReadToEnd();
                        if (string.IsNullOrWhiteSpace(raw)) return new Dictionary<string, object>();
                        var d = serializer.Deserialize<Dictionary<string, object>>(raw);
                        return d ?? new Dictionary<string, object>();
                    }
                }
                catch (IOException)
                {
                    Thread.Sleep(8 * (attempt + 1));
                }
                catch
                {
                    break;
                }
            }
            return new Dictionary<string, object>();
        }

        public static void WriteJsonAtomicUnlocked(string path, object data, JavaScriptSerializer serializer)
        {
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            int pid = System.Diagnostics.Process.GetCurrentProcess().Id;
            string uid = Guid.NewGuid().ToString("N").Substring(0, 8);
            string tmp = string.Format("{0}.{1}.{2}.tmp", path, pid, uid);
            try
            {
                string json = serializer.Serialize(data);
                byte[] bytes = new UTF8Encoding(false).GetBytes(json);
                using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    fs.Write(bytes, 0, bytes.Length);
                    fs.Flush(true);
                }

                if (File.Exists(path))
                {
                    try
                    {
                        File.Replace(tmp, path, null, true);
                        return;
                    }
                    catch
                    {
                        // Fallback if ReplaceFileW fails on non-NTFS volume
                    }
                    File.Delete(path);
                }
                File.Move(tmp, path);
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }

        public static void WriteJsonAtomic(string path, object data, JavaScriptSerializer serializer)
        {
            WithFileLock(path, 3000, () => WriteJsonAtomicUnlocked(path, data, serializer));
        }

        public static void AppendJsonLineSafe(string path, object entry, JavaScriptSerializer serializer)
        {
            WithFileLock(path, 3000, () =>
            {
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                byte[] bytes = new UTF8Encoding(false).GetBytes(serializer.Serialize(entry) + "\n");
                using (var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
                {
                    fs.Write(bytes, 0, bytes.Length);
                    fs.Flush();
                }
            });
        }
    }

    public sealed class TranscriptTelemetry
    {
        public long FileLengthBytes;
        public int LatestUserStepIndex = -1;
        public long LatestUserCreatedAtMs;
        public bool LatestUserHasAttachment;
        public bool LatestUserHasHeavyMedia;
        public int LatestModelStepIndex = -1;
        public long LatestModelContextTokens;
        public long LatestModelOutputTokens;
        public bool LastStepIsCanceled;
        public int LastStepIndex = -1;
        public int LastCanceledStepIndex = -1;
        public long LastStepCreatedAtMs;
    }

    public static class TranscriptTailReader
    {
        public static string ResolveTranscriptPath(Dictionary<string, object> hookPayload, string convId)
        {
            if (hookPayload != null)
            {
                string[] keys = { "transcriptPath", "transcript_path" };
                for (int k = 0; k < keys.Length; k++)
                {
                    if (hookPayload.ContainsKey(keys[k]) && hookPayload[keys[k]] != null)
                    {
                        string tp = Convert.ToString(hookPayload[keys[k]]).Trim();
                        if (!string.IsNullOrEmpty(tp) && File.Exists(tp)) return tp;
                    }
                }
            }
            string customAgy = Environment.GetEnvironmentVariable("AGY_SUMMARY_DIR");
            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string agyDir = !string.IsNullOrWhiteSpace(customAgy) ? customAgy : Path.Combine(userProfile, ".gemini", "antigravity");
            return Path.Combine(agyDir, "brain", convId ?? "default", ".system_generated", "logs", "transcript.jsonl");
        }

        // Reads complete newline-delimited UTF-8 JSON lines backwards up to maxScanBytes (default 512 KiB)
        // by raw byte offsets before UTF-8 decoding, safely handling >35 KB lines and partial mid-flush tails!
        public static List<string> ReadCompleteTailLines(string transcriptPath, int maxLines, int maxScanBytes)
        {
            var lines = new List<string>();
            if (string.IsNullOrEmpty(transcriptPath) || !File.Exists(transcriptPath)) return lines;

            using (var fs = new FileStream(transcriptPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                long fileLen = fs.Length;
                if (fileLen <= 0L) return lines;

                int readLen = (int)Math.Min(fileLen, (long)Math.Max(65536, maxScanBytes));
                long startPos = fileLen - readLen;
                fs.Seek(startPos, SeekOrigin.Begin);

                byte[] buf = new byte[readLen];
                int totalRead = 0;
                while (totalRead < readLen)
                {
                    int n = fs.Read(buf, totalRead, readLen - totalRead);
                    if (n <= 0) break;
                    totalRead += n;
                }
                if (totalRead <= 0) return lines;

                int endIdx = totalRead - 1;
                while (endIdx >= 0 && (buf[endIdx] == (byte)'\r' || buf[endIdx] == (byte)'\n' || buf[endIdx] == (byte)' '))
                    endIdx--;
                if (endIdx < 0) return lines;

                if (buf[endIdx] != (byte)'}')
                {
                    while (endIdx >= 0 && buf[endIdx] != (byte)'\n') endIdx--;
                    while (endIdx >= 0 && (buf[endIdx] == (byte)'\r' || buf[endIdx] == (byte)'\n')) endIdx--;
                }

                int lineEnd = endIdx;
                for (int i = endIdx; i >= 0 && lines.Count < maxLines; i--)
                {
                    if (buf[i] == (byte)'\n')
                    {
                        int segStart = i + 1;
                        int segLen = lineEnd - segStart + 1;
                        if (segLen > 1)
                        {
                            string s = Encoding.UTF8.GetString(buf, segStart, segLen).Trim();
                            if (s.StartsWith("{") && s.EndsWith("}")) lines.Add(s);
                        }
                        lineEnd = i - 1;
                        while (lineEnd >= 0 && buf[lineEnd] == (byte)'\r') lineEnd--;
                        i = lineEnd + 1;
                    }
                }

                if (startPos == 0L && lineEnd >= 1 && lines.Count < maxLines)
                {
                    string first = Encoding.UTF8.GetString(buf, 0, lineEnd + 1).Trim();
                    if (first.StartsWith("{") && first.EndsWith("}")) lines.Add(first);
                }
            }
            lines.Reverse();
            return lines;
        }

        public static TranscriptTelemetry InspectTail(string transcriptPath, JavaScriptSerializer serializer)
        {
            if (string.IsNullOrEmpty(transcriptPath) || !File.Exists(transcriptPath)) return null;
            try
            {
                var fi = new FileInfo(transcriptPath);
                List<string> tailLines = ReadCompleteTailLines(transcriptPath, 24, 524288);
                if (tailLines.Count == 0) return null;

                var tel = new TranscriptTelemetry { FileLengthBytes = fi.Length };
                for (int i = 0; i < tailLines.Count; i++)
                {
                    string ln = tailLines[i];
                    Dictionary<string, object> row = null;
                    try { row = serializer.Deserialize<Dictionary<string, object>>(ln); } catch { continue; }
                    if (row == null) continue;

                    int stepIdx = row.ContainsKey("step_index") && row["step_index"] != null ? Convert.ToInt32(row["step_index"]) : i;
                    string status = row.ContainsKey("status") && row["status"] != null ? Convert.ToString(row["status"]) : "";
                    string type = row.ContainsKey("type") && row["type"] != null ? Convert.ToString(row["type"]) : "";
                    string createdStr = row.ContainsKey("created_at") && row["created_at"] != null ? Convert.ToString(row["created_at"]) : "";
                    long createdMs = ParseIsoMs(createdStr);
                    bool isCanceled = string.Equals(status, "CANCELED", StringComparison.OrdinalIgnoreCase);

                    if (isCanceled)
                    {
                        tel.LastCanceledStepIndex = stepIdx;
                    }

                    if (i == tailLines.Count - 1)
                    {
                        tel.LastStepIndex = stepIdx;
                        tel.LastStepCreatedAtMs = createdMs;
                        tel.LastStepIsCanceled = isCanceled;
                    }

                    if (type == "USER_INPUT")
                    {
                        tel.LatestUserStepIndex = stepIdx;
                        tel.LatestUserCreatedAtMs = createdMs;
                        string content = row.ContainsKey("content") && row["content"] != null ? Convert.ToString(row["content"]) : "";
                        bool hasMediaArr = false;
                        if (row.ContainsKey("media") && row["media"] is ArrayList)
                        {
                            hasMediaArr = ((ArrayList)row["media"]).Count > 0;
                        }
                        DetectCitedAttachmentsInSingleTurn(content, hasMediaArr, out tel.LatestUserHasAttachment, out tel.LatestUserHasHeavyMedia);
                    }
                    else if (type == "PLANNER_RESPONSE")
                    {
                        tel.LatestModelStepIndex = stepIdx;
                        long inTok = row.ContainsKey("input_tokens") && row["input_tokens"] != null ? Convert.ToInt64(row["input_tokens"]) : 0L;
                        long cacheTok = row.ContainsKey("cache_read_tokens") && row["cache_read_tokens"] != null ? Convert.ToInt64(row["cache_read_tokens"]) : 0L;
                        long outTok = row.ContainsKey("output_tokens") && row["output_tokens"] != null ? Convert.ToInt64(row["output_tokens"]) : 0L;
                        if (inTok + cacheTok > 0L) tel.LatestModelContextTokens = inTok + cacheTok;
                        if (outTok > 0L) tel.LatestModelOutputTokens = outTok;
                    }
                }
                return tel;
            }
            catch
            {
                return null;
            }
        }

        public static void DetectCitedAttachmentsInSingleTurn(string rawText, bool hasMediaArray, out bool hasAttachment, out bool hasHeavyMedia)
        {
            string onlyThisTurn = ExplicitTargetParser.ExtractThisTurnTextWithoutSummary(rawText);
            string low = (onlyThisTurn ?? "").ToLowerInvariant();
            hasHeavyMedia = ContainsAny(low, ".mp4", ".mov", ".avi", ".mkv", ".bag", ".pcap", ".sldprt", ".sldasm", ".step", ".stp", ".zip", ".7z");
            hasAttachment = hasMediaArray || hasHeavyMedia || ContainsAny(low,
                "the user has uploaded", ".user_uploaded/", "@[", ".pdf", ".docx", ".xlsx", ".png", ".jpg", ".jpeg");
        }

        public static long ParseIsoMs(string iso)
        {
            if (string.IsNullOrWhiteSpace(iso)) return 0L;
            DateTimeOffset dto;
            if (DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out dto))
                return dto.ToUnixTimeMilliseconds();
            return 0L;
        }

        public static bool ContainsAny(string text, params string[] needles)
        {
            if (string.IsNullOrEmpty(text)) return false;
            for (int i = 0; i < needles.Length; i++)
                if (text.IndexOf(needles[i], StringComparison.Ordinal) >= 0) return true;
            return false;
        }
    }

    public static class ExplicitTargetParser
    {
        private static readonly Regex MediaDurationRegex = new Regex(
            @"(\d+(?:\.\d+)?|[一二两三四五六七八九十半]+)\s*(?:个)?(?:小时|钟头|分钟|hours?|hrs?|min(?:ute)?s?)\s*(?:的|左右|长)?\s*(?:视频|录像|录音|音频|录包|片段|素材|课程|会议|日志|mp4|mov|avi|bag)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex P2MicroTagRegex = new Regex(
            @"\s*\[~(\d+)t(\?!|!\?|\?|!)?\]\s*$",
            RegexOptions.Compiled);

        public static void ParsePromptDurations(string prompt, out int sustainedTargetSec, out int mentionedMediaSec)
        {
            sustainedTargetSec = 0;
            mentionedMediaSec = 0;
            if (string.IsNullOrWhiteSpace(prompt)) return;

            string raw = ExtractUserRequestOnly(prompt);
            string s = raw.ToLowerInvariant();

            foreach (Match mm in MediaDurationRegex.Matches(s))
            {
                int mSec = ParseDurationPhraseSeconds(mm.Value);
                if (mSec > mentionedMediaSec) mentionedMediaSec = mSec;
            }

            bool hasSustainedDirective = TranscriptTailReader.ContainsAny(s,
                "持续", "连续运行", "连续跑", "长时间压测", "压测", "烤机", "监控", "定时巡检", "每隔", "跑满",
                "run for ", "monitor for ", "soak test", "stress test for ");
            if (!hasSustainedDirective) return;

            string cleaned = MediaDurationRegex.Replace(s, " ");
            sustainedTargetSec = ParseDurationPhraseSeconds(cleaned);
        }

        public static int ParseSustainedRunTargetSeconds(string prompt)
        {
            int sustained, media;
            ParsePromptDurations(prompt, out sustained, out media);
            return sustained;
        }

        private static int ParseDurationPhraseSeconds(string cleaned)
        {
            if (string.IsNullOrWhiteSpace(cleaned)) return 0;
            int bestSec = 0;
            if (cleaned.Contains("半个小时") || cleaned.Contains("半小时")) bestSec = Math.Max(bestSec, 1800);
            if (cleaned.Contains("一个半小时") || cleaned.Contains("一小时半")) bestSec = Math.Max(bestSec, 5400);
            else if (cleaned.Contains("一个小时") || cleaned.Contains("一小时")) bestSec = Math.Max(bestSec, 3600);
            if (cleaned.Contains("两个小时") || cleaned.Contains("两小时") || cleaned.Contains("二小时")) bestSec = Math.Max(bestSec, 7200);
            if (cleaned.Contains("三个小时") || cleaned.Contains("三小时")) bestSec = Math.Max(bestSec, 10800);

            var cnMinMap = new Dictionary<string, int>
            {
                { "十分钟", 600 }, { "十五分钟", 900 }, { "二十分钟", 1200 },
                { "三十分钟", 1800 }, { "四十五分钟", 2700 }, { "六十分钟", 3600 }, { "九十分钟", 5400 }
            };
            foreach (var kv in cnMinMap)
            {
                if (cleaned.Contains(kv.Key)) bestSec = Math.Max(bestSec, kv.Value);
            }

            foreach (Match m in Regex.Matches(cleaned, @"(\d+(?:\.\d+)?)\s*(?:个)?(?:小时|钟头|hours?|hrs?\b)"))
            {
                double v;
                if (double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out v))
                {
                    int sec = (int)Math.Round(v * 3600.0);
                    if (sec >= 60 && sec <= 86400) bestSec = Math.Max(bestSec, sec);
                }
            }
            foreach (Match m in Regex.Matches(cleaned, @"(\d+(?:\.\d+)?)\s*(?:分钟|min(?:ute)?s?\b)"))
            {
                double v;
                if (double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out v))
                {
                    int sec = (int)Math.Round(v * 60.0);
                    if (sec >= 60 && sec <= 86400) bestSec = Math.Max(bestSec, sec);
                }
            }
            return bestSec;
        }

        public static bool IsContinuationReply(string prompt)
        {
            string clean = ExtractUserRequestOnly(prompt).Trim();
            if (string.IsNullOrEmpty(clean)) return true;
            if (clean.Length > 28) return false;
            string low = clean.ToLowerInvariant();
            if (TranscriptTailReader.ContainsAny(low, "?", "？", "为什么", "为啥", "啥情况")) return false;
            return TranscriptTailReader.ContainsAny(low,
                "继续", "接着", "开始", "好", "好的", "行", "可以", "确认", "同意", "做起来", "开工",
                "方案a", "方案b", "选a", "选b", "1", "2", "3", "continue", "proceed", "go ahead", "ok", "yes");
        }

        // Strict P2 Micro-Tag parser: rejects 0 turns, duplicate flags (?? / !!), negative, or >60 malformed tags.
        public static bool TryParseP2FocusMicroTag(string rawFocus, out string cleanFocus, out int remTurns, out bool isUncertain, out bool isHeavy)
        {
            cleanFocus = (rawFocus ?? "").Trim();
            remTurns = -1;
            isUncertain = false;
            isHeavy = false;
            if (string.IsNullOrEmpty(cleanFocus)) return false;

            // Reject any malformed trailing [~...] tag without crashing and strip it cleanly if valid
            int bracketIdx = cleanFocus.LastIndexOf("[~", StringComparison.Ordinal);
            if (bracketIdx < 0) return false;

            Match m = P2MicroTagRegex.Match(cleanFocus);
            if (!m.Success) return false;

            int k;
            if (!int.TryParse(m.Groups[1].Value, out k) || k <= 0 || k > 60)
                return false;

            string flags = m.Groups[2].Success ? m.Groups[2].Value : "";
            isUncertain = flags.IndexOf('?') >= 0;
            isHeavy = flags.IndexOf('!') >= 0;
            remTurns = k;
            cleanFocus = cleanFocus.Substring(0, m.Index).Trim();
            return true;
        }

        public static string ExtractThisTurnTextWithoutSummary(string rawText)
        {
            if (string.IsNullOrEmpty(rawText)) return "";
            string s = rawText;
            int endSum = s.IndexOf("</CONTEXT_SUMMARY>", StringComparison.OrdinalIgnoreCase);
            if (endSum >= 0) s = s.Substring(endSum + "</CONTEXT_SUMMARY>".Length);
            return s.Trim();
        }

        public static string ExtractUserRequestOnly(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            string s = ExtractThisTurnTextWithoutSummary(text);
            int idx1 = s.LastIndexOf("<USER_REQUEST>", StringComparison.OrdinalIgnoreCase);
            int idx2 = s.LastIndexOf("</USER_REQUEST>", StringComparison.OrdinalIgnoreCase);
            if (idx1 >= 0 && idx2 > idx1)
            {
                int start = idx1 + "<USER_REQUEST>".Length;
                return s.Substring(start, idx2 - start).Trim();
            }
            int metaIdx = s.IndexOf("<ADDITIONAL_METADATA>", StringComparison.OrdinalIgnoreCase);
            if (metaIdx > 0) return s.Substring(0, metaIdx).Trim();
            return s.Trim();
        }
    }

    // Unified Single-Source-of-Truth Conditional Survival Quantile Estimator
    public static class SurvivalEtaEngine
    {
        public static readonly int[] StandardCheckpointsSec = new[] { 0, 15, 30, 45, 90 };

        private static readonly object CorpusCacheLock = new object();
        private static string CachedCorpusPath = "";
        private static long CachedCorpusTicks = -1L;
        private static List<Dictionary<string, object>> CachedCorpus = null;

        public static List<Dictionary<string, object>> LoadCorpusCached(string dataDir, JavaScriptSerializer serializer)
        {
            if (string.IsNullOrEmpty(dataDir)) return GetBootstrapCorpus();
            string path = Path.Combine(dataDir, "history", "survival_corpus.json");
            lock (CorpusCacheLock)
            {
                try
                {
                    if (!File.Exists(path)) return GetBootstrapCorpus();
                    long ticks = File.GetLastWriteTimeUtc(path).Ticks;
                    if (CachedCorpus != null && CachedCorpusPath == path && CachedCorpusTicks == ticks)
                        return CachedCorpus;

                    var root = AtomicFileStore.ReadJsonSafe(path, serializer);
                    var list = new List<Dictionary<string, object>>();
                    if (root != null && root.ContainsKey("missions") && root["missions"] is ArrayList)
                    {
                        var arr = (ArrayList)root["missions"];
                        for (int i = 0; i < arr.Count; i++)
                        {
                            var d = arr[i] as Dictionary<string, object>;
                            if (d != null) list.Add(d);
                        }
                    }
                    CachedCorpusPath = path;
                    CachedCorpusTicks = ticks;
                    CachedCorpus = list.Count > 0 ? list : GetBootstrapCorpus();
                    return CachedCorpus;
                }
                catch
                {
                    return CachedCorpus ?? GetBootstrapCorpus();
                }
            }
        }

        public static string ClassifyModelTier(string modelName)
        {
            string m = (modelName ?? "").ToLowerInvariant();
            if (m.Contains("flash-lite") || m.Contains("flash_lite") || m.Contains("low")) return "fast";
            if (m.Contains("flash")) return "fast";
            if (m.Contains("xhigh") || m.Contains("high") || m.Contains("auto")) return "high";
            return "standard";
        }

        public static string ClassifyPromptIntentAtT0(string rawPrompt, bool hasAttachment, bool hasHeavyMedia)
        {
            string clean = ExplicitTargetParser.ExtractUserRequestOnly(rawPrompt);
            string low = clean.ToLowerInvariant();
            if (string.IsNullOrEmpty(low)) return "short_query";

            if (hasHeavyMedia) return "heavy_media_or_sys";

            bool isMechFastPart = TranscriptTailReader.ContainsAny(low, "小垫片", "垫片", "螺栓", "螺母", "外径", "内径", "倒角")
                                  && TranscriptTailReader.ContainsAny(low, "mm", "step", "stl", "尽快", "快速", "简单");
            bool isVisualSvg = !isMechFastPart && (
                TranscriptTailReader.ContainsAny(low, "画一个", "画一只", "画一幅", "画个", "绘制", "插画", "动画", "交互式", "看板", "仪表盘", "svg", "canvas", "generative_ui")
                || (TranscriptTailReader.ContainsAny(low, "画", "设计", "制作") && TranscriptTailReader.ContainsAny(low, "网页", "界面", "海报", "自行车", "动物", "人物"))
            );
            if (isVisualSvg) return "visual_svg";

            bool isRemoteOrSys = TranscriptTailReader.ContainsAny(low,
                "nuc", "ssh", "jetson", "树莓派", "开发板", "服务器", "工控机", "动捕", "打印机", "驱动", "局域网", "端口")
                || (TranscriptTailReader.ContainsAny(low, "找一找", "找一下", "之前有没有") && TranscriptTailReader.ContainsAny(low, "个月前", "以前", "历史", "备份", "zip"));
            if (isRemoteOrSys) return "inspect_or_ssh";

            // Short execution approval triggers ("开始", "1 2 做起来", "方案a 然后开工") kick off full implementation
            if (clean.Length <= 26 && !TranscriptTailReader.ContainsAny(low, "?", "？", "吗", "呢")
                && TranscriptTailReader.ContainsAny(low, "开始", "继续", "做起来", "开工", "开干", "搞起来", "方案a", "方案b"))
            {
                return "create_or_code";
            }

            bool hasHeavyEngineering = TranscriptTailReader.ContainsAny(low,
                "重构", "升级", "压测", "热更新", "多轮", "监督学习", "完整", "全面", "编译并推送",
                "refactor", "architecture", "benchmark");
            bool hasMutation = TranscriptTailReader.ContainsAny(low,
                "修改", "修复", "实现", "开发", "编写", "重构", "升级", "编译", "构建", "压测", "实测",
                "推送", "部署", "安装", "创建", "生成", "填写", "合成",
                "implement", "fix", "build", "deploy", "refactor", "create");

            // Plan / explanation / summary / review requests: distinguish brief conversational Q&A (<=36 chars) from deep analysis/architecture plans!
            bool isDeepPlanOrAudit = TranscriptTailReader.ContainsAny(low, "详细", "实施方案", "开发方案", "测试方案", "好好分析", "排查", "调研", "审阅", "对比");
            if (isDeepPlanOrAudit && !hasHeavyEngineering && !hasAttachment)
            {
                return "quick_task";
            }

            bool isBriefExplain = !hasHeavyEngineering && !hasMutation && !hasAttachment && clean.Length <= 44
                && TranscriptTailReader.ContainsAny(low,
                    "?", "？", "吗", "呢", "是啥", "是什么", "啥情况", "为什么", "为啥", "咋样", "怎么样",
                    "怎么拆", "命令", "laizhe", "来着", "总结一下", "接下来");
            if (isBriefExplain) return "short_query";

            if (isMechFastPart || (!hasHeavyEngineering && !hasAttachment && clean.Length <= 48 && TranscriptTailReader.ContainsAny(low, "速查", "小测", "指南", "检查一下", "查一下", "看看", "方案", "总结")))
            {
                return "quick_task";
            }

            if (hasMutation || hasAttachment) return "create_or_code";

            if (clean.Length <= 32) return "short_query";

            return "quick_task";
        }

        public static List<Dictionary<string, object>> GetBootstrapCorpus()
        {
            var list = new List<Dictionary<string, object>>();
            AddBoot(list, "high", "short_query", false, false, new[] { 18, 24, 30, 36, 44, 50, 54, 62, 74, 92 });
            AddBoot(list, "high", "quick_task", false, false, new[] { 34, 48, 62, 78, 96, 125, 165 });
            AddBoot(list, "high", "inspect_or_ssh", false, false, new[] { 45, 65, 90, 118, 158, 220, 310, 520, 892 });
            AddBoot(list, "high", "create_or_code", false, false, new[] { 50, 74, 96, 138, 185, 245, 325, 486, 700, 980 });
            AddBoot(list, "high", "create_or_code", true, false, new[] { 72, 112, 163, 195, 278, 365, 486, 720 });
            AddBoot(list, "high", "visual_svg", false, false, new[] { 74, 110, 131, 168, 230, 302, 385 });
            AddBoot(list, "high", "heavy_media_or_sys", true, true, new[] { 165, 290, 486, 750, 908, 1035, 1420, 1829 });
            AddBoot(list, "standard", "short_query", false, false, new[] { 12, 18, 26, 34, 46, 62 });
            AddBoot(list, "standard", "create_or_code", false, false, new[] { 36, 56, 85, 125, 190, 280, 440 });
            AddBoot(list, "fast", "short_query", false, false, new[] { 6, 10, 15, 22, 32 });
            AddBoot(list, "fast", "create_or_code", false, false, new[] { 18, 30, 48, 75, 130 });
            return list;
        }

        private static void AddBoot(List<Dictionary<string, object>> list, string tier, string intent, bool att, bool heavy, int[] durs)
        {
            for (int i = 0; i < durs.Length; i++)
            {
                int d = durs[i];
                bool hasErr = d >= 300 && (i % 2 == 1);
                bool hasStp = d >= 240;
                list.Add(new Dictionary<string, object>
                {
                    { "convHash", "boot_" + tier + "_" + intent + "_" + i },
                    { "tsMs", 0L },
                    { "modelTier", tier },
                    { "intent", intent },
                    { "hasAtt", att },
                    { "hasHeavy", heavy },
                    { "actualSec", d },
                    { "toolsAt15", intent == "short_query" ? 0 : 1 },
                    { "toolsAt30", intent == "short_query" ? (d > 45 ? 0 : 1) : (d > 240 ? 2 : 1) },
                    { "toolsAt45", intent == "short_query" ? 0 : (d > 240 ? 3 : 2) },
                    { "toolsAt90", intent == "short_query" ? 0 : (d > 300 ? 6 : 3) },
                    { "errAt15", 0 },
                    { "errAt30", hasErr && d >= 450 ? 1 : 0 },
                    { "errAt45", hasErr ? 1 : 0 },
                    { "errAt90", hasErr ? 1 : 0 },
                    { "stepsAt15", hasStp && d >= 320 },
                    { "stepsAt30", hasStp },
                    { "stepsAt45", hasStp },
                    { "stepsAt90", hasStp },
                    { "editsAt30", (intent == "create_or_code" && d <= 140) ? 1 : 0 },
                    { "editsAt45", (intent == "create_or_code" && d <= 200) ? 1 : 0 },
                    { "editsAt90", (intent == "create_or_code" && d <= 360) ? 1 : 0 },
                    { "silentAt30", (intent == "visual_svg" || intent == "short_query") ? 24 : 8 },
                    { "silentAt45", (intent == "visual_svg" && d >= 160) ? 36 : 10 },
                    { "silentAt90", (intent == "visual_svg" && d >= 220) ? 65 : 12 },
                    { "isBootstrap", true }
                });
            }
        }

        public static double WeightedQuantile(List<double> values, List<double> weights, double q)
        {
            int n = values.Count;
            if (n == 0) return 30.0;
            if (n == 1) return values[0];

            int[] idx = new int[n];
            double totalW = 0.0;
            for (int i = 0; i < n; i++)
            {
                idx[i] = i;
                totalW += Math.Max(1e-6, weights[i]);
            }
            Array.Sort(idx, (a, b) => values[a].CompareTo(values[b]));

            double target = Math.Max(0.0, Math.Min(1.0, q)) * totalW;
            double cum = 0.0;
            for (int k = 0; k < n; k++)
            {
                int i = idx[k];
                double w = Math.Max(1e-6, weights[i]);
                double prevCum = cum;
                cum += w;
                if (cum >= target)
                {
                    if (k == 0) return values[i];
                    int prevI = idx[k - 1];
                    double frac = w > 1e-9 ? (target - prevCum) / w : 0.5;
                    return values[prevI] + frac * (values[i] - values[prevI]);
                }
            }
            return values[idx[n - 1]];
        }

        private static string NearestCausalBucketSuffix(int elapsedSec)
        {
            if (elapsedSec >= 75) return "90";
            if (elapsedSec >= 38) return "45";
            if (elapsedSec >= 23) return "30";
            return "15";
        }

        // Single-Source-of-Truth causal conditional survival quantile estimator:
        // P50 remaining time + [P10, P90] interval from risk set R(t) = { i : T_i > elapsedSec }
        public static Dictionary<string, object> EvaluateCausalPrediction(
            Dictionary<string, object> causalSnap,
            List<Dictionary<string, object>> corpus,
            List<int> activeChildRemSecs)
        {
            int elapsedSec = Math.Max(0, GetInt(causalSnap, "elapsedSec", 0));
            string status = GetStr(causalSnap, "status", "running");
            string modelName = GetStr(causalSnap, "modelName", "auto");
            string modelTier = ClassifyModelTier(modelName);
            string prompt = GetStr(causalSnap, "lastUserInput", "");
            bool hasAtt = GetBool(causalSnap, "hasCitedAttachment", false);
            bool hasHeavy = GetBool(causalSnap, "hasHeavyMedia", false);
            string intent = GetStr(causalSnap, "promptIntent", "");
            if (string.IsNullOrEmpty(intent))
                intent = ClassifyPromptIntentAtT0(prompt, hasAtt, hasHeavy);

            int explicitTarget = GetInt(causalSnap, "explicitTargetSec", 0);
            bool targetIsUpperBound = GetBool(causalSnap, "explicitTargetIsUpperBound", false);
            int invCount = GetInt(causalSnap, "invocationCount", 0);
            int workTools = GetInt(causalSnap, "workToolCount", 0);
            int editsCount = GetInt(causalSnap, "editsCount", 0);
            int cmdsAfterEdit = GetInt(causalSnap, "cmdsAfterEditCount", 0);
            int errorCount = GetInt(causalSnap, "errorCount", 0);
            int consecErrors = GetInt(causalSnap, "consecutiveErrors", 0);
            int searchProbes = GetInt(causalSnap, "searchProbeCount", 0);
            int silentInFlightSec = GetInt(causalSnap, "silentInFlightSec", 0);
            bool hasSteps = GetBool(causalSnap, "hasExplicitSteps", false);
            int doneSteps = GetInt(causalSnap, "doneSteps", 0);
            int totalSteps = GetInt(causalSnap, "totalSteps", 0);
            double stepWeightedFrac = GetDouble(causalSnap, "stepWeightedDoneFrac", 0.0);
            string skillWf = GetStr(causalSnap, "detectedSkillWorkflow", "");
            if (skillWf == "generative_visual") intent = "visual_svg";

            // P2 Optional Micro-Tag Experiment fields (default OFF: p2HintRemTurns == -1)
            int p2HintRemTurns = GetInt(causalSnap, "p2HintRemTurns", -1);
            bool p2HintUncertain = GetBool(causalSnap, "p2HintUncertain", false);
            bool p2HintHeavy = GetBool(causalSnap, "p2HintHeavy", false);

            if (status == "completed")
            {
                return new Dictionary<string, object>
                {
                    { "progressPercent", 100 },
                    { "timeRatioPercent", 100 },
                    { "elapsedSec", elapsedSec },
                    { "etaPointSec", 0 },
                    { "etaMinSec", 0 },
                    { "etaMaxSec", 0 },
                    { "totalPointSec", elapsedSec },
                    { "totalMinSec", elapsedSec },
                    { "totalMaxSec", elapsedSec },
                    { "confidence", "high" },
                    { "mode", "completed" },
                    { "survivorCount", 0 },
                    { "scopeExpanded", false },
                    { "scopeExpandedReason", "" },
                    { "progressBar", RenderAsciiBar(100, 16) }
                };
            }

            // 1. Explicit sustained-duration run (e.g. "持续监控 15 分钟", NOT media duration or NotificationTimeoutSeconds!)
            if (explicitTarget > 0 && !targetIsUpperBound)
            {
                int remT = elapsedSec < explicitTarget
                    ? (explicitTarget - elapsedSec)
                    : Math.Max(15, (int)Math.Round((elapsedSec - explicitTarget) * 0.25));
                int minT = Math.Max(1, (int)Math.Round(remT * 0.90));
                int maxT = Math.Max(minT + 4, (int)Math.Round(remT * 1.12));
                int totT = elapsedSec + remT;
                int pctT = Math.Max(1, Math.Min(99, (int)Math.Round((elapsedSec * 100.0) / Math.Max(1, totT))));
                return new Dictionary<string, object>
                {
                    { "progressPercent", pctT },
                    { "timeRatioPercent", pctT },
                    { "elapsedSec", elapsedSec },
                    { "etaPointSec", remT },
                    { "etaMinSec", minT },
                    { "etaMaxSec", maxT },
                    { "totalPointSec", totT },
                    { "totalMinSec", elapsedSec + minT },
                    { "totalMaxSec", elapsedSec + maxT },
                    { "confidence", elapsedSec <= explicitTarget ? "high" : "low" },
                    { "mode", "sustained_target" },
                    { "survivorCount", 1 },
                    { "scopeExpanded", elapsedSec > explicitTarget },
                    { "scopeExpandedReason", elapsedSec > explicitTarget ? "超出预设持续时长，已重新估时" : "" },
                    { "progressBar", RenderAsciiBar(pctT, 16) }
                };
            }

            // 2. Build risk set R(t) = { i : T_i > elapsedSec }, each historical mission contributing at most once!
            var pool = new List<Dictionary<string, object>>();
            int realSurvivors = 0;
            if (corpus != null)
            {
                for (int i = 0; i < corpus.Count; i++)
                {
                    var rec = corpus[i];
                    if (rec == null || GetBool(rec, "ambiguousIdle", false)) continue;
                    int actS = GetInt(rec, "actualSec", 0);
                    if (actS > elapsedSec)
                    {
                        pool.Add(rec);
                        if (!GetBool(rec, "isBootstrap", false)) realSurvivors++;
                    }
                }
            }
            if (realSurvivors < 18)
            {
                var boots = GetBootstrapCorpus();
                for (int i = 0; i < boots.Count; i++)
                {
                    if (GetInt(boots[i], "actualSec", 0) > elapsedSec)
                        pool.Add(boots[i]);
                }
            }

            bool inLongSilentStream = (workTools <= 1 && silentInFlightSec >= 32) || silentInFlightSec >= 48;
            bool inIterativeSearchOrRetry = errorCount > 0 || consecErrors > 0 || (searchProbes >= 3 && editsCount == 0);
            bool inVerifiedWrapup = editsCount >= 1 && consecErrors == 0 && (cmdsAfterEdit >= 1 || (intent == "visual_svg" && silentInFlightSec < 22));
            string cSuf = NearestCausalBucketSuffix(elapsedSec);

            var remVals = new List<double>();
            var remWeights = new List<double>();
            var broadWeights = new List<double>();
            double sumW = 0.0, sumW2 = 0.0;

            // First count exact cohort survivors (same modelTier + same effectiveIntent)
            bool escalatedShortQuery = (intent == "short_query" || intent == "quick_task")
                && (workTools >= 2 || editsCount > 0 || errorCount > 0 || hasSteps);
            string effectiveIntent = escalatedShortQuery ? (editsCount > 0 ? "create_or_code" : "inspect_or_ssh") : intent;

            int exactCohortRealCount = 0;
            for (int i = 0; i < pool.Count; i++)
            {
                var rec = pool[i];
                if (!GetBool(rec, "isBootstrap", false)
                    && GetStr(rec, "modelTier", "high") == modelTier
                    && GetStr(rec, "intent", "") == effectiveIntent)
                {
                    exactCohortRealCount++;
                }
            }
            // When exact cohort has >= 15 real survivors, isolate it cleanly (0.06 cross-intent weight); when < 15, smoothly widen to broad tier risk-set!
            double crossIntentMismatchWeight = exactCohortRealCount >= 15
                ? 0.14
                : (exactCohortRealCount >= 8 ? 0.25 : 0.48);

            for (int i = 0; i < pool.Count; i++)
            {
                var rec = pool[i];
                int tHist = GetInt(rec, "actualSec", 0);
                double rem = (double)(tHist - elapsedSec);
                if (rem <= 0.0) continue;

                bool isBoot = GetBool(rec, "isBootstrap", false);
                double baseW = isBoot ? (realSurvivors >= 18 ? 0.12 : 0.45) : 1.0;

                string rTier = GetStr(rec, "modelTier", "high");
                double tierMult = (rTier == modelTier) ? 2.4 : 0.45;
                double wBroad = baseW * tierMult;
                double w = wBroad;

                string rIntent = GetStr(rec, "intent", "create_or_code");
                if (rIntent == effectiveIntent)
                {
                    w *= 3.5;
                }
                else
                {
                    w *= crossIntentMismatchWeight;
                }

                if (hasHeavy && GetBool(rec, "hasHeavy", false)) w *= 3.6;
                else if (!hasHeavy && GetBool(rec, "hasHeavy", false)) w *= 0.22;

                if (hasAtt == GetBool(rec, "hasAtt", false)) w *= 1.35;

                // Strictly causal conditioning at checkpoint c <= elapsedSec (comparing against historical state AT time c, never future state!)
                if (elapsedSec >= 15)
                {
                    int rStartedToolsAtC = GetInt(rec, "startedToolsAt" + cSuf, GetInt(rec, "toolsAt" + cSuf, -1));
                    int rToolsAtC = GetInt(rec, "toolsAt" + cSuf, -1);
                    int rErrAtC = GetInt(rec, "errAt" + cSuf, 0);
                    bool rStepsAtC = GetBool(rec, "stepsAt" + cSuf, false);
                    int rEditsAtC = GetInt(rec, "editsAt" + cSuf, 0);
                    int rSilentAtC = GetInt(rec, "silentAt" + cSuf, -1);

                    int liveStartedTools = Math.Max(workTools, GetInt(causalSnap, "startedWorkToolCount", workTools));

                    if (hasSteps == rStepsAtC) w *= 2.1;
                    else w *= 0.48;

                    // Pure-text 0-tool regime ONLY applies to short_query / quick_task when silent stream < 38s
                    if (elapsedSec >= 25 && rStartedToolsAtC >= 0)
                    {
                        if (liveStartedTools == 0 && !hasSteps && silentInFlightSec < 38
                            && (effectiveIntent == "short_query" || effectiveIntent == "quick_task"))
                        {
                            w *= (rStartedToolsAtC == 0 && !rStepsAtC) ? 2.6 : 0.20;
                        }
                        else if (liveStartedTools >= 1 || hasSteps || editsCount > 0)
                        {
                            if (rStartedToolsAtC == 0 && !rStepsAtC) w *= 0.22;
                        }
                    }

                    if (inIterativeSearchOrRetry)
                    {
                        w *= (rErrAtC > 0 || rToolsAtC >= 3) ? 2.6 : 0.48;
                    }
                    else if (errorCount == 0 && rErrAtC > 0)
                    {
                        w *= 0.65;
                    }

                    if ((editsCount > 0) == (rEditsAtC > 0)) w *= 1.45;

                    if (inLongSilentStream && rSilentAtC >= 0)
                    {
                        w *= (rSilentAtC >= 24 || rIntent == "visual_svg") ? 2.5 : 0.55;
                    }

                    if (rStartedToolsAtC >= 0)
                    {
                        double diffTools = Math.Log(1.0 + liveStartedTools) - Math.Log(1.0 + rStartedToolsAtC);
                        w *= Math.Exp(-0.55 * diffTools * diffTools);
                    }
                }

                remVals.Add(rem);
                remWeights.Add(w);
                broadWeights.Add(wBroad);
                sumW += w;
                sumW2 += w * w;
            }

            double p50Rem, p10Rem, p90Rem;
            string estMode = "empirical_survival_quantile";
            string conf;
            double nEff = sumW2 > 1e-9 ? ((sumW * sumW) / sumW2) : 0.0;

            if (remVals.Count >= 5)
            {
                // Shrink smoothly toward broad tier risk-set when fine-grained effective sample size nEff < 10
                double shrink = nEff >= 10.0 ? 0.0 : Math.Max(0.0, Math.Min(0.65, (10.0 - nEff) / 10.0));
                if (shrink > 0.02)
                {
                    var mixedW = new List<double>(remWeights.Count);
                    double meanFine = sumW / Math.Max(1, remWeights.Count);
                    double sumBroad = 0.0;
                    for (int i = 0; i < broadWeights.Count; i++) sumBroad += broadWeights[i];
                    double meanBroad = sumBroad / Math.Max(1, broadWeights.Count);
                    double scaleB = meanBroad > 1e-9 ? (meanFine / meanBroad) : 1.0;
                    for (int i = 0; i < remWeights.Count; i++)
                    {
                        mixedW.Add((1.0 - shrink) * remWeights[i] + shrink * (broadWeights[i] * scaleB));
                    }
                    remWeights = mixedW;
                }

                p50Rem = WeightedQuantile(remVals, remWeights, 0.50);
                p10Rem = WeightedQuantile(remVals, remWeights, 0.10);
                p90Rem = WeightedQuantile(remVals, remWeights, 0.90);

                // Small-sample epistemic widening so P10-P90 interval stays honest when survivors are scarce
                if (nEff < 12.0)
                {
                    double widen = 1.0 + Math.Min(0.35, (12.0 - nEff) * 0.03);
                    p10Rem = Math.Max(2.0, p10Rem / widen);
                    p90Rem = p90Rem * widen;
                }

                conf = (nEff >= 16.0 && !inIterativeSearchOrRetry && !inLongSilentStream && elapsedSec >= 20) ? "high" : "medium";
                if (consecErrors > 0 || inLongSilentStream || nEff < 7.0) conf = "low";
            }
            else
            {
                // Extreme right-tail beyond historical maximum: Pareto / Lomax heavy-tail continuation
                estMode = "pareto_heavy_tail_fallback";
                p50Rem = Math.Max(30.0, elapsedSec * 0.48);
                p10Rem = Math.Max(10.0, elapsedSec * 0.14);
                p90Rem = Math.Max(p50Rem + 40.0, elapsedSec * 1.25);
                conf = "low";
            }

            // 3. Fuse structured update_steps live pace when explicit checklist is active
            if (hasSteps && totalSteps >= 2 && elapsedSec >= 12)
            {
                double frac = Math.Max(0.08, Math.Min(0.95, stepWeightedFrac > 0.01 ? stepWeightedFrac : ((doneSteps + 0.35) / (double)totalSteps)));
                double stepPaceRem = elapsedSec * ((1.0 - frac) / frac);
                double wStep = doneSteps >= 2 ? 0.55 : (doneSteps == 1 ? 0.42 : 0.25);
                double logBlend = (1.0 - wStep) * Math.Log(1.0 + p50Rem) + wStep * Math.Log(1.0 + Math.Max(8.0, stepPaceRem));
                double newP50 = Math.Max(4.0, Math.Exp(logBlend) - 1.0);
                double ratio = p50Rem > 1.0 ? (newP50 / p50Rem) : 1.0;
                p50Rem = newP50;
                p10Rem = Math.Max(2.0, p10Rem * Math.Min(1.5, Math.Max(0.55, ratio)));
                p90Rem = Math.Max(p50Rem + 8.0, p90Rem * Math.Max(0.75, Math.Min(2.2, ratio)));
                estMode = "survival_plus_step_pace";
            }

            // 4. Verified post-deliverable wrap-up variance collapse
            if (inVerifiedWrapup && !hasSteps && intent == "visual_svg")
            {
                p50Rem = Math.Min(p50Rem, editsCount >= 2 ? 16.0 : 24.0);
                p10Rem = Math.Min(p10Rem, 7.0);
                p90Rem = Math.Min(p90Rem, 48.0);
            }

            // 5. Optional P2 Micro-Tag Experiment Fusion (smooth decay, discarded once budget exceeded)
            if (p2HintRemTurns > 0)
            {
                int completedInv = Math.Max(0, invCount - 1);
                double obsTurnSec = completedInv >= 1 && elapsedSec >= 15
                    ? Math.Max(14.0, Math.Min(180.0, (double)elapsedSec / completedInv))
                    : (modelTier == "high" ? 44.0 : (modelTier == "fast" ? 14.0 : 28.0));
                // Smooth heavy-turn decay across completed invocations (no abrupt cliff from 1.75 to 1.0 at inv 2!)
                if (p2HintHeavy)
                {
                    double heavyBoost = 1.0 + 0.70 * Math.Exp(-0.65 * completedInv);
                    obsTurnSec *= heavyBoost;
                }
                double beta = p2HintUncertain ? 1.42 : 1.20;
                double tagRem = beta * p2HintRemTurns * obsTurnSec;
                double wTag = p2HintUncertain ? 0.35 : 0.48;
                p50Rem = Math.Exp((1.0 - wTag) * Math.Log(1.0 + p50Rem) + wTag * Math.Log(1.0 + tagRem)) - 1.0;
                if (p2HintUncertain)
                {
                    p90Rem = Math.Max(p90Rem, p50Rem * 1.90);
                    conf = "low";
                }
                estMode = "p2_tag_experiment_blend";
            }

            // 6. Parallel child subagent critical-path aggregation: max(mainRem, max(childRem) + 20s merge)
            if (activeChildRemSecs != null && activeChildRemSecs.Count > 0)
            {
                int maxChild = 0;
                for (int c = 0; c < activeChildRemSecs.Count; c++)
                    if (activeChildRemSecs[c] > maxChild) maxChild = activeChildRemSecs[c];
                if (maxChild + 20 > p50Rem)
                {
                    p50Rem = maxChild + 20;
                    p10Rem = Math.Max(p10Rem, maxChild + 8);
                    p90Rem = Math.Max(p90Rem, (maxChild + 20) * 1.50);
                    estMode = "parallel_critical_path";
                }
            }

            // 7. Upper-bound schedule cap (schedule/polling that may finish early only acts as upper bound!)
            if (explicitTarget > 0 && targetIsUpperBound && elapsedSec < explicitTarget)
            {
                int remCap = explicitTarget - elapsedSec;
                p90Rem = Math.Max(p50Rem + 10.0, Math.Min(p90Rem, remCap * 1.15));
            }

            int remPoint = Math.Max(2, (int)Math.Round(p50Rem));
            int remMin = Math.Max(1, Math.Min(remPoint - 1, (int)Math.Round(p10Rem)));
            int remMax = Math.Max(remPoint + 3, (int)Math.Round(p90Rem));
            int totalPoint = elapsedSec + remPoint;
            int totalMin = elapsedSec + remMin;
            int totalMax = elapsedSec + remMax;

            // Option A (方案A): Strict arithmetic time ratio (1%-99% while running; 100% ONLY on confirmed completed)
            int timeRatioPct = Math.Max(1, Math.Min(99, (int)Math.Round((elapsedSec * 100.0) / Math.Max(1, totalPoint))));
            if (status == "waiting_user" || status == "canceled" || status == "stopped_error" || status == "paused_unfinished")
            {
                int frozenPct = GetInt(causalSnap, "frozenProgressPercent", timeRatioPct);
                if (frozenPct > 0 && frozenPct < 100) timeRatioPct = frozenPct;
            }

            // Honest scope-expansion indicator ("新增排查范围，已重新估时")
            int anchorTot = GetInt(causalSnap, "anchorTotalPointSec", 0);
            int peakPct = GetInt(causalSnap, "peakTimeRatioPercent", 0);
            bool scopeExpanded = false;
            string scopeReason = "";
            if (anchorTot > 0 && totalPoint >= (int)(anchorTot * 1.35) && (totalPoint - anchorTot) >= 45)
            {
                scopeExpanded = true;
                scopeReason = "新增排查范围，已重新估时";
            }
            else if (peakPct >= 18 && timeRatioPct <= peakPct - 5)
            {
                scopeExpanded = true;
                scopeReason = "新增排查范围，已重新估时";
            }

            return new Dictionary<string, object>
            {
                { "progressPercent", timeRatioPct },
                { "timeRatioPercent", timeRatioPct },
                { "elapsedSec", elapsedSec },
                { "etaPointSec", remPoint },
                { "etaMinSec", remMin },
                { "etaMaxSec", remMax },
                { "totalPointSec", totalPoint },
                { "totalMinSec", totalMin },
                { "totalMaxSec", totalMax },
                { "confidence", conf },
                { "mode", estMode },
                { "survivorCount", remVals.Count },
                { "effectiveSampleSize", Math.Round(nEff, 1) },
                { "scopeExpanded", scopeExpanded },
                { "scopeExpandedReason", scopeReason },
                { "progressBar", RenderAsciiBar(timeRatioPct, 16) }
            };
        }

        public static Dictionary<string, object> BuildLiveCausalSnapshot(Dictionary<string, object> state, long liveActiveElapsedMs, long nowMs)
        {
            int elapsedSec = Math.Max(0, (int)Math.Round(liveActiveElapsedMs / 1000.0));
            string status = GetStr(state, "status", "running");
            bool hasSteps = HasExplicitSteps(state);
            int doneSteps = 0, totalSteps = 0;
            double stepFrac = 0.0;
            if (hasSteps)
            {
                var steps = state["steps"] as ArrayList;
                if (steps != null)
                {
                    totalSteps = steps.Count;
                    for (int i = 0; i < steps.Count; i++)
                    {
                        var s = steps[i] as Dictionary<string, object>;
                        if (s == null) continue;
                        string st = GetStr(s, "status", "pending");
                        if (st == "done" || st == "skipped") doneSteps++;
                    }
                    if (totalSteps > 0) stepFrac = (doneSteps + 0.35) / (double)totalSteps;
                }
            }

            long lastHookAtMs = GetLong(state, "lastHookAtMs", GetLong(state, "updatedAtMs", nowMs));
            long invStart = GetLong(state, "currentInvocationStartMs", 0L);
            long toolStart = GetLong(state, "currentToolStartMs", 0L);
            int silentSec = 0;
            if (status == "running" || status == "retrying")
            {
                long refStart = invStart > 0L ? invStart : (toolStart > 0L ? toolStart : lastHookAtMs);
                if (refStart > 0L && nowMs >= refStart)
                    silentSec = (int)Math.Min(7200L, (nowMs - refStart) / 1000L);
            }

            // Compute active P2 micro-tag remaining turns by decrementing completed responses since tag emission;
            // discard expired hints once budget is exceeded!
            int p2Rem = -1;
            bool p2Unc = false, p2Hvy = false;
            if (Environment.GetEnvironmentVariable("TASK_ETA_P2_TAG_EXPERIMENT") == "1")
            {
                int rawTagTurns = GetInt(state, "p2TagBaseTurns", -1);
                int tagCompletedResponsesAtEmit = GetInt(state, "p2TagCompletedResponsesAtEmit", 0);
                int curCompletedResponses = GetInt(state, "completedResponsesCount", 0);
                if (rawTagTurns > 0)
                {
                    int left = rawTagTurns - Math.Max(0, curCompletedResponses - tagCompletedResponsesAtEmit);
                    if (left > 0)
                    {
                        p2Rem = left;
                        p2Unc = GetBool(state, "p2TagUncertain", false);
                        p2Hvy = GetBool(state, "p2TagHeavy", false);
                    }
                }
            }

            var frozenCps = state.ContainsKey("frozenCheckpoints") ? state["frozenCheckpoints"] as Dictionary<string, object> : null;
            int anchorTot = GetInt(state, "initialTotalPointSec", 0);
            if (frozenCps != null && frozenCps.ContainsKey("t15"))
            {
                var cp15 = frozenCps["t15"] as Dictionary<string, object>;
                if (cp15 != null && GetInt(cp15, "totalPointSec", 0) > 0)
                    anchorTot = GetInt(cp15, "totalPointSec", anchorTot);
            }

            return new Dictionary<string, object>
            {
                { "elapsedSec", elapsedSec },
                { "status", status },
                { "modelName", GetStr(state, "modelName", "auto") },
                { "lastUserInput", GetStr(state, "lastUserInput", "") },
                { "hasCitedAttachment", GetBool(state, "hasCitedAttachment", false) },
                { "hasHeavyMedia", GetBool(state, "hasHeavyMedia", false) },
                { "promptIntent", GetStr(state, "promptIntent", "") },
                { "explicitTargetSec", GetInt(state, "explicitTargetSec", 0) },
                { "explicitTargetIsUpperBound", GetBool(state, "explicitTargetIsUpperBound", false) },
                { "invocationCount", GetInt(state, "invocationCount", 0) },
                { "startedWorkToolCount", GetInt(state, "workToolCount", 0) },
                { "workToolCount", GetInt(state, "workToolCount", 0) },
                { "editsCount", GetInt(state, "editsCount", 0) },
                { "cmdsAfterEditCount", GetInt(state, "cmdsAfterEditCount", 0) },
                { "errorCount", GetInt(state, "errorCount", 0) },
                { "consecutiveErrors", GetInt(state, "consecutiveErrors", 0) },
                { "searchProbeCount", GetInt(state, "searchProbeCount", 0) },
                { "silentInFlightSec", silentSec },
                { "hasExplicitSteps", hasSteps },
                { "doneSteps", doneSteps },
                { "totalSteps", totalSteps },
                { "stepWeightedDoneFrac", stepFrac },
                { "detectedSkillWorkflow", GetStr(state, "detectedSkillWorkflow", "") },
                { "p2HintRemTurns", p2Rem },
                { "p2HintUncertain", p2Unc },
                { "p2HintHeavy", p2Hvy },
                { "anchorTotalPointSec", anchorTot },
                { "peakTimeRatioPercent", GetInt(state, "peakTimeRatioPercent", 0) },
                { "frozenProgressPercent", GetInt(state, "frozenProgressPercent", 0) }
            };
        }

        // Strictly causal replay of factEvents up to exact checkpointSec (0, 15, 30, 45, 90) with ZERO future information!
        public static Dictionary<string, object> BuildCausalSnapshotAt(Dictionary<string, object> state, int checkpointSec)
        {
            long checkpointMs = checkpointSec * 1000L;
            var events = state.ContainsKey("factEvents") ? state["factEvents"] as ArrayList : null;

            int invCount = 0, workTools = 0, editsCount = 0, cmdsAfterEdit = 0, errorCount = 0, consecErrors = 0, searchProbes = 0;
            bool hasSteps = false;
            int doneSteps = 0, totalSteps = 0;
            double stepFrac = 0.0;
            string skillWf = "";
            int explicitTargetAtT = GetInt(state, "promptExplicitTargetSec", 0);
            bool targetUpperAtT = false;
            long lastEvtMs = 0L;
            bool inOpenSegment = true;

            if (events != null)
            {
                for (int i = 0; i < events.Count; i++)
                {
                    var ev = events[i] as Dictionary<string, object>;
                    if (ev == null) continue;
                    long tMs = GetLong(ev, "tMs", 0L);
                    if (tMs > checkpointMs) break; // STRICT CAUSAL CUTOFF: never read events after checkpointSec!

                    lastEvtMs = tMs;
                    string kind = GetStr(ev, "evt", "");
                    string tool = GetStr(ev, "tool", "");
                    bool ok = GetBool(ev, "ok", true);

                    if (kind == "PreInvocation")
                    {
                        invCount++;
                        inOpenSegment = true;
                    }
                    else if (kind == "PostInvocation")
                    {
                        inOpenSegment = false;
                    }
                    else if (kind == "PreToolUse")
                    {
                        inOpenSegment = true;
                        if (tool == "update_steps")
                        {
                            hasSteps = true;
                            doneSteps = GetInt(ev, "doneSteps", doneSteps);
                            totalSteps = GetInt(ev, "totalSteps", totalSteps);
                            stepFrac = totalSteps > 0 ? ((doneSteps + 0.35) / (double)totalSteps) : 0.0;
                        }
                        string wf = GetStr(ev, "skillWf", "");
                        if (!string.IsNullOrEmpty(wf)) skillWf = wf;
                        int evTarget = GetInt(ev, "explicitTargetSec", 0);
                        if (evTarget > explicitTargetAtT)
                        {
                            explicitTargetAtT = evTarget;
                            targetUpperAtT = GetBool(ev, "targetIsUpperBound", false);
                        }
                    }
                    else if (kind == "PostToolUse")
                    {
                        inOpenSegment = false;
                        if (!IsMetaTool(tool))
                        {
                            workTools++;
                            if (tool == "edit_file" || tool == "write_file")
                            {
                                editsCount++;
                                cmdsAfterEdit = 0;
                            }
                            else if (tool == "run_command")
                            {
                                if (editsCount == 0) searchProbes++;
                                else if (ok) cmdsAfterEdit++;
                            }
                            else if (tool == "read_file" || tool == "search_web")
                            {
                                if (editsCount == 0) searchProbes++;
                            }
                        }
                        if (!ok)
                        {
                            errorCount++;
                            consecErrors++;
                        }
                        else
                        {
                            consecErrors = 0;
                        }
                    }
                }
            }

            int silentSec = inOpenSegment ? Math.Max(0, (int)((checkpointMs - lastEvtMs) / 1000L)) : 0;

            return new Dictionary<string, object>
            {
                { "elapsedSec", checkpointSec },
                { "status", "running" },
                { "modelName", GetStr(state, "modelName", "auto") },
                { "lastUserInput", GetStr(state, "lastUserInput", "") },
                { "hasCitedAttachment", GetBool(state, "hasCitedAttachment", false) },
                { "hasHeavyMedia", GetBool(state, "hasHeavyMedia", false) },
                { "promptIntent", GetStr(state, "promptIntent", "") },
                { "explicitTargetSec", explicitTargetAtT },
                { "explicitTargetIsUpperBound", targetUpperAtT },
                { "invocationCount", invCount },
                { "workToolCount", workTools },
                { "editsCount", editsCount },
                { "cmdsAfterEditCount", cmdsAfterEdit },
                { "errorCount", errorCount },
                { "consecutiveErrors", consecErrors },
                { "searchProbeCount", searchProbes },
                { "silentInFlightSec", silentSec },
                { "hasExplicitSteps", hasSteps },
                { "doneSteps", doneSteps },
                { "totalSteps", totalSteps },
                { "stepWeightedDoneFrac", stepFrac },
                { "detectedSkillWorkflow", skillWf }
            };
        }

        // Freezes immutable checkpoint predictions at 0s, 15s, 30s, 45s, 90s and first_tool.
        // Once written, a checkpoint entry is NEVER overwritten!
        public static bool EnsureFrozenCheckpoints(
            Dictionary<string, object> state,
            List<Dictionary<string, object>> corpus,
            long liveActiveElapsedMs,
            bool isCompleted,
            long nowMs)
        {
            bool changed = false;
            int elapsedSec = Math.Max(0, (int)Math.Round(liveActiveElapsedMs / 1000.0));
            var frozen = state.ContainsKey("frozenCheckpoints") ? state["frozenCheckpoints"] as Dictionary<string, object> : null;
            if (frozen == null)
            {
                frozen = new Dictionary<string, object>();
                state["frozenCheckpoints"] = frozen;
                changed = true;
            }

            for (int i = 0; i < StandardCheckpointsSec.Length; i++)
            {
                int cp = StandardCheckpointsSec[i];
                string key = "t" + cp;
                if (frozen.ContainsKey(key)) continue;

                if (cp < elapsedSec || (cp == 0 && elapsedSec == 0))
                {
                    bool exactNow = Math.Abs(elapsedSec - cp) <= 1;
                    var snap = exactNow
                        ? BuildLiveCausalSnapshot(state, cp * 1000L, nowMs)
                        : BuildCausalSnapshotAt(state, cp);
                    var pred = EvaluateCausalPrediction(snap, corpus, null);
                    frozen[key] = BuildFrozenRecord(cp, !exactNow, snap, pred, nowMs);
                    if (cp == 0 && GetInt(state, "initialTotalPointSec", 0) <= 0)
                    {
                        state["initialTotalPointSec"] = GetInt(pred, "totalPointSec", 30);
                        state["initialTotalMinSec"] = GetInt(pred, "totalMinSec", 20);
                        state["initialTotalMaxSec"] = GetInt(pred, "totalMaxSec", 45);
                        state["baselineSource"] = GetStr(snap, "promptIntent", "survival_t0");
                    }
                    changed = true;
                }
                else if (isCompleted && cp >= elapsedSec)
                {
                    frozen[key] = new Dictionary<string, object>
                    {
                        { "checkpointSec", cp },
                        { "status", "completed_early" },
                        { "actualActiveSec", elapsedSec },
                        { "engineVersion", AtomicFileStore.EngineVersion },
                        { "recordedAtMs", nowMs }
                    };
                    changed = true;
                }
            }

            if (!frozen.ContainsKey("first_tool") && GetInt(state, "workToolCount", 0) >= 1)
            {
                int firstToolSec = GetInt(state, "firstWorkToolDoneSec", elapsedSec);
                var snapFt = Math.Abs(elapsedSec - firstToolSec) <= 1
                    ? BuildLiveCausalSnapshot(state, firstToolSec * 1000L, nowMs)
                    : BuildCausalSnapshotAt(state, firstToolSec);
                var predFt = EvaluateCausalPrediction(snapFt, corpus, null);
                frozen["first_tool"] = BuildFrozenRecord(firstToolSec, Math.Abs(elapsedSec - firstToolSec) > 1, snapFt, predFt, nowMs);
                changed = true;
            }
            else if (isCompleted && !frozen.ContainsKey("first_tool"))
            {
                frozen["first_tool"] = new Dictionary<string, object>
                {
                    { "checkpointSec", elapsedSec },
                    { "status", "completed_without_work_tool" },
                    { "actualActiveSec", elapsedSec },
                    { "engineVersion", AtomicFileStore.EngineVersion },
                    { "recordedAtMs", nowMs }
                };
                changed = true;
            }

            return changed;
        }

        private static Dictionary<string, object> BuildFrozenRecord(
            int cpSec,
            bool replayedCausally,
            Dictionary<string, object> snap,
            Dictionary<string, object> pred,
            long nowMs)
        {
            return new Dictionary<string, object>
            {
                { "checkpointSec", cpSec },
                { "status", "predicted" },
                { "engineVersion", AtomicFileStore.EngineVersion },
                { "replayedCausally", replayedCausally },
                { "recordedAtMs", nowMs },
                { "etaPointSec", GetInt(pred, "etaPointSec", 0) },
                { "etaMinSec", GetInt(pred, "etaMinSec", 0) },
                { "etaMaxSec", GetInt(pred, "etaMaxSec", 0) },
                { "totalPointSec", GetInt(pred, "totalPointSec", 0) },
                { "totalMinSec", GetInt(pred, "totalMinSec", 0) },
                { "totalMaxSec", GetInt(pred, "totalMaxSec", 0) },
                { "progressPercent", GetInt(pred, "progressPercent", 0) },
                { "confidence", GetStr(pred, "confidence", "medium") },
                { "mode", GetStr(pred, "mode", "") },
                { "survivorCount", GetInt(pred, "survivorCount", 0) },
                {
                    "evidence", new Dictionary<string, object>
                    {
                        { "intent", GetStr(snap, "promptIntent", "") },
                        { "workTools", GetInt(snap, "workToolCount", 0) },
                        { "edits", GetInt(snap, "editsCount", 0) },
                        { "errors", GetInt(snap, "errorCount", 0) },
                        { "silentSec", GetInt(snap, "silentInFlightSec", 0) },
                        { "hasSteps", GetBool(snap, "hasExplicitSteps", false) }
                    }
                }
            };
        }

        public static ArrayList BuildCausalAutoStages(Dictionary<string, object> state, int expectedTotalSec)
        {
            string status = GetStr(state, "status", "running");
            bool isDone = status == "completed";
            string intent = GetStr(state, "promptIntent", "create_or_code");
            if (GetStr(state, "detectedSkillWorkflow", "") == "generative_visual") intent = "visual_svg";

            long llmMs = GetLong(state, "llmTotalMs", 0L);
            var bd = state.ContainsKey("pluginBreakdownMs") ? state["pluginBreakdownMs"] as Dictionary<string, object> : null;
            if (bd != null && GetLong(bd, "LLM Thinking", 0L) > llmMs)
                llmMs = GetLong(bd, "LLM Thinking", 0L);
            long coreMs = bd != null ? GetLong(bd, "Core Tools", 0L) : 0L;
            long cmdMs = bd != null ? GetLong(bd, "Shell & Commands", 0L) : 0L;
            long pluginMs = 0L;
            if (bd != null)
            {
                foreach (var kv in bd)
                {
                    if (kv.Key.StartsWith("Plugin:") || kv.Key.StartsWith("Subagents"))
                        pluginMs += GetLong(bd, kv.Key, 0L);
                }
            }

            int workCalls = GetInt(state, "workToolCount", 0);
            int edits = GetInt(state, "editsCount", 0);
            long planLlm = GetLong(state, "llmPhasePlanMs", 0L);
            if (planLlm == 0L && llmMs > 0L)
                planLlm = workCalls > 0 ? Math.Min(llmMs, Math.Max(3000L, llmMs / 4)) : llmMs;
            long execLlm = Math.Max(0L, llmMs - planLlm);

            var stages = new ArrayList();
            int expTot = Math.Max(15, expectedTotalSec);

            if (intent == "short_query" && workCalls == 0)
            {
                long s1 = isDone ? (long)(llmMs * 0.78) : llmMs;
                long s2 = isDone ? Math.Max(1000L, llmMs - s1) : 0L;
                stages.Add(MakeStage("1. 问题解析与推理规划", "调研探索", isDone ? "done" : "in_progress", s1, 0L, 0L, 0L, (int)Math.Max(6, Math.Round(expTot * 0.75))));
                stages.Add(MakeStage("2. 结论组织与回复输出", "通用执行", isDone ? "done" : "pending", s2, 0L, 0L, 0L, (int)Math.Max(4, Math.Round(expTot * 0.25))));
                return stages;
            }

            if (intent == "visual_svg")
            {
                string s1St = (workCalls > 0 || edits > 0 || isDone) ? "done" : "in_progress";
                string s2St = (edits > 0 || isDone) ? "done" : ((workCalls > 0) ? "in_progress" : "pending");
                string s3St = isDone ? "done" : (edits > 0 ? "in_progress" : "pending");
                long s1Core = edits > 0 ? Math.Min(coreMs, 400L) : coreMs;
                long s2Core = edits > 0 ? Math.Max(0L, coreMs - s1Core) : 0L;
                long s3Llm = (isDone || edits > 0) ? Math.Min(execLlm, Math.Max(1000L, execLlm / 6)) : 0L;
                long s2Llm = Math.Max(0L, execLlm - s3Llm);

                stages.Add(MakeStage("1. 需求解析与规范加载", "调研探索", s1St, planLlm, s1Core, 0L, pluginMs, (int)Math.Max(10, Math.Round(expTot * 0.14))));
                stages.Add(MakeStage("2. 矢量组件与交互代码生成", "编码实现", s2St, s2Llm, s2Core, cmdMs, 0L, (int)Math.Max(35, Math.Round(expTot * 0.72))));
                stages.Add(MakeStage("3. 产物校验与渲染收尾", "通用执行", s3St, s3Llm, 0L, 0L, 0L, (int)Math.Max(10, Math.Round(expTot * 0.14))));
                return stages;
            }

            bool hasTools = workCalls > 0;
            bool hasMutOrDeep = edits > 0 || cmdMs > 0L || workCalls >= 3;
            string p1 = (hasTools || isDone) ? "done" : "in_progress";
            string p2 = (hasMutOrDeep || isDone) ? "done" : (hasTools ? "in_progress" : "pending");
            string p3 = isDone ? "done" : (hasMutOrDeep ? "in_progress" : "pending");
            string p4 = isDone ? "done" : "pending";

            long wrapLlm = isDone ? Math.Min(execLlm, Math.Max(1000L, execLlm / 5)) : 0L;
            long midLlm = Math.Max(0L, execLlm - wrapLlm);
            long s2LlmMid = hasMutOrDeep ? 0L : midLlm;
            long s3LlmMid = hasMutOrDeep ? midLlm : 0L;
            long readCore = edits > 0 ? Math.Min(coreMs, 600L) : coreMs;
            long writeCore = edits > 0 ? Math.Max(0L, coreMs - readCore) : 0L;

            stages.Add(MakeStage("1. 需求解析与执行规划", "调研探索", p1, planLlm, 0L, 0L, 0L, (int)Math.Max(8, Math.Round(expTot * 0.18))));
            stages.Add(MakeStage("2. 上下文探测与环境核对", "调研探索", p2, s2LlmMid, readCore, hasMutOrDeep ? Math.Min(cmdMs, 2000L) : cmdMs, pluginMs, (int)Math.Max(10, Math.Round(expTot * 0.22))));
            stages.Add(MakeStage(intent == "inspect_or_ssh" ? "3. 深度排查与命令验证" : "3. 代码实现与工具执行", edits > 0 ? "编码实现" : "构建测试", p3, s3LlmMid, writeCore, hasMutOrDeep ? Math.Max(0L, cmdMs - Math.Min(cmdMs, 2000L)) : 0L, 0L, (int)Math.Max(18, Math.Round(expTot * 0.45))));
            stages.Add(MakeStage("4. 结果复核与交付输出", "通用执行", p4, wrapLlm, 0L, 0L, 0L, (int)Math.Max(6, Math.Round(expTot * 0.15))));
            return stages;
        }

        private static Dictionary<string, object> MakeStage(string title, string catLabel, string status, long llmMs, long coreMs, long cmdMs, long pluginMs, int expectedSec)
        {
            if (status == "pending" || status == "skipped")
            {
                llmMs = 0L; coreMs = 0L; cmdMs = 0L; pluginMs = 0L;
            }
            long sumMs = llmMs + coreMs + cmdMs + pluginMs;
            string sub = status == "done" ? "已完成" : (status == "in_progress" ? "当前阶段执行中" : "待执行");
            return new Dictionary<string, object>
            {
                { "title", title },
                { "status", status },
                { "category", "default" },
                { "categoryLabel", catLabel },
                { "durationMs", status == "done" ? sumMs : 0L },
                { "expectedSec", expectedSec },
                { "llmMs", llmMs },
                { "coreToolMs", coreMs },
                { "cmdMs", cmdMs },
                { "pluginMs", pluginMs },
                { "errorCount", 0L },
                { "currentSubPhase", sub },
                { "isAutoStage", true }
            };
        }

        public static bool HasExplicitSteps(Dictionary<string, object> state)
        {
            if (state == null || !state.ContainsKey("steps")) return false;
            var steps = state["steps"] as ArrayList;
            if (steps == null || steps.Count == 0) return false;
            for (int i = 0; i < steps.Count; i++)
            {
                var s = steps[i] as Dictionary<string, object>;
                if (s != null && !GetBool(s, "isAutoStage", false)) return true;
            }
            return false;
        }

        public static bool IsMetaTool(string toolName)
        {
            if (string.IsNullOrEmpty(toolName)) return true;
            return toolName == "update_focus"
                || toolName == "update_steps"
                || toolName == "send_message"
                || toolName == "manage_task"
                || toolName == "manage_subagents"
                || toolName == "ask_question"
                || toolName.StartsWith("mcp_task-eta_");
        }

        public static string RenderAsciiBar(int pct, int width)
        {
            int filled = (int)Math.Round((Math.Max(0, Math.Min(100, pct)) / 100.0) * width);
            filled = Math.Max(0, Math.Min(width, filled));
            return new string('\u2588', filled) + new string('\u2591', width - filled);
        }

        public static string GetStr(Dictionary<string, object> d, string k, string defVal)
        {
            if (d != null && d.ContainsKey(k) && d[k] != null) return Convert.ToString(d[k]);
            return defVal;
        }

        public static int GetInt(Dictionary<string, object> d, string k, int defVal)
        {
            if (d != null && d.ContainsKey(k) && d[k] != null)
            {
                try { return Convert.ToInt32(d[k]); } catch { }
            }
            return defVal;
        }

        public static long GetLong(Dictionary<string, object> d, string k, long defVal)
        {
            if (d != null && d.ContainsKey(k) && d[k] != null)
            {
                try { return Convert.ToInt64(d[k]); } catch { }
            }
            return defVal;
        }

        public static double GetDouble(Dictionary<string, object> d, string k, double defVal)
        {
            if (d != null && d.ContainsKey(k) && d[k] != null)
            {
                try { return Convert.ToDouble(d[k], CultureInfo.InvariantCulture); } catch { }
            }
            return defVal;
        }

        public static bool GetBool(Dictionary<string, object> d, string k, bool defVal)
        {
            if (d != null && d.ContainsKey(k) && d[k] != null)
            {
                try { return Convert.ToBoolean(d[k]); } catch { }
            }
            return defVal;
        }
    }
}
