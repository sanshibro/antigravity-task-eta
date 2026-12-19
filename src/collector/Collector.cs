using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

namespace AntigravityTaskEta
{
    public static class Collector
    {
        private const long IdleGapCapMs = 120000; // Exclude >120s human approval pauses

        public static int Main(string[] args)
        {
            Console.OutputEncoding = new UTF8Encoding(false);

            string rawInput = "";
            try
            {
                using (var reader = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8))
                {
                    rawInput = reader.ReadToEnd();
                }
            }
            catch
            {
                WriteUtf8Line("{}");
                return 0;
            }

            if (string.IsNullOrWhiteSpace(rawInput))
            {
                WriteUtf8Line("{}");
                return 0;
            }

            var serializer = new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024 };
            Dictionary<string, object> payload;
            try
            {
                payload = serializer.Deserialize<Dictionary<string, object>>(rawInput);
            }
            catch
            {
                WriteUtf8Line("{}");
                return 0;
            }

            if (payload == null)
            {
                WriteUtf8Line("{}");
                return 0;
            }

            try
            {
                string responseJson = ProcessEvent(payload, serializer);
                WriteUtf8Line(responseJson);
            }
            catch
            {
                // Always fail open with valid empty JSON so we never block agent execution
                string evt = GetStr(payload, "hookEventName", "");
                if (evt == "PreToolUse")
                    WriteUtf8Line("{\"decision\":\"allow\"}");
                else if (evt == "Stop")
                    WriteUtf8Line("{\"decision\":\"stop\"}");
                else
                    WriteUtf8Line("{}");
            }
            return 0;
        }

        private static void WriteUtf8Line(string text)
        {
            byte[] bytes = Encoding.UTF8.GetBytes((text ?? "{}") + "\n");
            using (Stream stdout = Console.OpenStandardOutput())
            {
                stdout.Write(bytes, 0, bytes.Length);
                stdout.Flush();
            }
        }

        private static string ProcessEvent(Dictionary<string, object> payload, JavaScriptSerializer serializer)
        {
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            string convId = SanitizeId(GetStr(payload, "conversationId", "default"));
            string hookEvent = GetStr(payload, "hookEventName", "");
            string modelName = GetStr(payload, "modelName", "auto");
            string artifactDir = GetStr(payload, "artifactDirectoryPath", "");

            string dataDir = ResolveDataDir(artifactDir);
            string stateDir = Path.Combine(dataDir, "state");
            string historyDir = Path.Combine(dataDir, "history");
            string extDir = Path.Combine(dataDir, "external_progress");
            Directory.CreateDirectory(stateDir);
            Directory.CreateDirectory(historyDir);
            Directory.CreateDirectory(extDir);

            string statePath = Path.Combine(stateDir, convId + ".json");
            string ewmaPath = Path.Combine(historyDir, "ewma.json");
            string activePointerPath = Path.Combine(stateDir, "_latest.json");

            var ewma = LoadJsonDict(ewmaPath, serializer);
            var state = LoadJsonDict(statePath, serializer);

            if (state.Count == 0 || hookEvent == "SessionStart")
            {
                state = CreateInitialState(convId, modelName, nowMs);
            }

            state["modelName"] = modelName;
            long prevUpdated = GetLong(state, "updatedAtMs", nowMs);
            long deltaMs = Math.Max(0L, nowMs - prevUpdated);
            if (deltaMs <= IdleGapCapMs && GetStr(state, "status", "running") != "completed")
            {
                state["activeElapsedMs"] = GetLong(state, "activeElapsedMs", 0L) + deltaMs;
            }
            state["updatedAtMs"] = nowMs;

            // Check optional external progress file from partner scripts/plugins
            string extPath = Path.Combine(extDir, convId + ".json");
            if (File.Exists(extPath))
            {
                var extData = LoadJsonDict(extPath, serializer);
                if (extData.Count > 0)
                {
                    state["externalProgress"] = extData;
                }
            }

            string outputJson = "{}";

            if (hookEvent == "SessionStart")
            {
                state["status"] = "running";
                RecomputeEta(state, ewma, nowMs);
                outputJson = "{}";
            }
            else if (hookEvent == "PreInvocation")
            {
                int invNum = (int)GetLong(payload, "invocationNum", 0L);
                if (invNum == 0)
                {
                    // New user turn inside an existing conversation: reset turn timer and stale steps from previous turn
                    state["turnStartedAtMs"] = nowMs;
                    state["activeElapsedMs"] = 0L;
                    state["consecutiveErrors"] = 0L;
                    state["status"] = "running";
                    state["steps"] = new ArrayList();
                    state["lastRenderedMilestoneKey"] = "";
                }
                state["invocationCount"] = GetLong(state, "invocationCount", 0L) + 1L;
                state["currentInvocationStartMs"] = nowMs;
                state["currentActivity"] = "LLM 思考与规划中";

                RecomputeEta(state, ewma, nowMs);
                outputJson = BuildOptionalMilestoneMarkdown(state, invNum, serializer);
            }
            else if (hookEvent == "PostInvocation")
            {
                long startMs = GetLong(state, "currentInvocationStartMs", nowMs);
                long durMs = ClampDuration(nowMs - startMs);
                state["llmTotalMs"] = GetLong(state, "llmTotalMs", 0L) + durMs;
                AddBucketMs(state, "LLM Thinking", durMs);
                AttributeToActiveStep(state, "llmMs", durMs, "LLM 推理规划", false);
                UpdateEwma(ewma, "model:" + modelName, durMs / 1000.0);
                state["currentInvocationStartMs"] = 0L;
                RecomputeEta(state, ewma, nowMs);
                outputJson = "{}";
            }
            else if (hookEvent == "PreToolUse")
            {
                var toolCall = GetDict(payload, "toolCall");
                string toolName = GetStr(toolCall, "name", "unknown_tool");
                var toolArgs = GetDict(toolCall, "args");

                state["toolCallCount"] = GetLong(state, "toolCallCount", 0L) + 1L;
                state["currentToolName"] = toolName;
                state["currentToolStartMs"] = nowMs;
                state["currentActivity"] = DescribeToolActivity(toolName, toolArgs);

                if (toolName == "update_steps")
                {
                    IngestUpdateSteps(state, toolArgs, nowMs);
                }

                RecomputeEta(state, ewma, nowMs);
                // Pure non-intrusive observer: never overwrite arguments or block other plugins
                outputJson = "{\"decision\":\"allow\"}";
            }
            else if (hookEvent == "PostToolUse")
            {
                var toolCall = GetDict(payload, "toolCall");
                string toolName = GetStr(toolCall, "name", GetStr(state, "currentToolName", "unknown_tool"));
                var toolArgs = GetDict(toolCall, "args");
                string errStr = GetStr(payload, "error", "");

                long startMs = GetLong(state, "currentToolStartMs", nowMs);
                long durMs = ClampDuration(nowMs - startMs);
                state["toolTotalMs"] = GetLong(state, "toolTotalMs", 0L) + durMs;

                string bucket = ClassifyPluginOrToolBucket(toolName);
                AddBucketMs(state, bucket, durMs);

                string stepField = "coreToolMs";
                string subPhase = "文件与上下文工具";
                if (toolName == "run_command") { stepField = "cmdMs"; subPhase = "终端命令执行"; }
                else if (toolName.StartsWith("mcp_") || toolName == "invoke_subagent" || toolName == "run_workflow") { stepField = "pluginMs"; subPhase = "插件与子代理协同"; }
                bool hasErr = !string.IsNullOrEmpty(errStr);
                if (hasErr) subPhase = "报错修复重试";
                AttributeToActiveStep(state, stepField, durMs, subPhase, hasErr);

                string ewmaKey = BuildToolEwmaKey(toolName, toolArgs);
                UpdateEwma(ewma, ewmaKey, durMs / 1000.0);

                if (!string.IsNullOrEmpty(errStr))
                {
                    state["errorCount"] = GetLong(state, "errorCount", 0L) + 1L;
                    state["consecutiveErrors"] = GetLong(state, "consecutiveErrors", 0L) + 1L;
                    state["status"] = "retrying";
                }
                else
                {
                    state["consecutiveErrors"] = 0L;
                    state["status"] = "running";
                }

                if (toolName == "update_steps")
                {
                    IngestUpdateSteps(state, toolArgs, nowMs);
                }

                UpdateRecentTools(state, toolName);
                state["currentToolStartMs"] = 0L;
                RecomputeEta(state, ewma, nowMs);
                outputJson = "{}";
            }
            else if (hookEvent == "Stop")
            {
                string reason = GetStr(payload, "terminationReason", "NO_TOOL_CALL");
                state["status"] = "completed";
                state["terminationReason"] = reason;
                state["currentActivity"] = "任务已完成";
                long totalTurnSec = Math.Max(1L, GetLong(state, "activeElapsedMs", 1000L) / 1000L);
                UpdateEwma(ewma, "turn_total:" + modelName, (double)totalTurnSec);
                RecomputeEta(state, ewma, nowMs);
                outputJson = "{\"decision\":\"stop\"}";
            }

            SaveJsonAtomically(statePath, state, serializer);
            SaveJsonAtomically(ewmaPath, ewma, serializer);
            SaveJsonAtomically(activePointerPath, new Dictionary<string, object>
            {
                { "latestConversationId", convId },
                { "updatedAtMs", nowMs }
            }, serializer);

            return outputJson;
        }

        private static void IngestUpdateSteps(Dictionary<string, object> state, Dictionary<string, object> toolArgs, long nowMs)
        {
            if (toolArgs == null || !toolArgs.ContainsKey("steps")) return;
            var rawSteps = toolArgs["steps"] as ArrayList;
            if (rawSteps == null) return;

            var prevSteps = state.ContainsKey("steps") ? state["steps"] as ArrayList : null;
            var prevMap = new Dictionary<string, Dictionary<string, object>>();
            if (prevSteps != null)
            {
                foreach (object item in prevSteps)
                {
                    var d = item as Dictionary<string, object>;
                    if (d != null)
                    {
                        string t = GetStr(d, "title", "");
                        if (!string.IsNullOrEmpty(t) && !prevMap.ContainsKey(t))
                            prevMap[t] = d;
                    }
                }
            }

            var normalized = new ArrayList();
            foreach (object item in rawSteps)
            {
                var d = item as Dictionary<string, object>;
                if (d == null) continue;
                string title = GetStr(d, "title", "Step");
                string status = GetStr(d, "status", "pending");
                string category = ClassifyStepCategory(title);

                long startedAt = 0L;
                long durationMs = 0L;
                long llmMs = 0L, coreToolMs = 0L, cmdMs = 0L, pluginMs = 0L, errCnt = 0L, toolCalls = 0L;
                string subPhase = status == "done" ? "已完成" : (status == "in_progress" ? "准备执行" : "待执行");
                if (prevMap.ContainsKey(title))
                {
                    var old = prevMap[title];
                    startedAt = GetLong(old, "startedAtMs", 0L);
                    durationMs = GetLong(old, "durationMs", 0L);
                    llmMs = GetLong(old, "llmMs", 0L);
                    coreToolMs = GetLong(old, "coreToolMs", 0L);
                    cmdMs = GetLong(old, "cmdMs", 0L);
                    pluginMs = GetLong(old, "pluginMs", 0L);
                    errCnt = GetLong(old, "errorCount", 0L);
                    toolCalls = GetLong(old, "toolCalls", 0L);
                    string oldSub = GetStr(old, "currentSubPhase", "");
                    if (!string.IsNullOrEmpty(oldSub) && status == "in_progress") subPhase = oldSub;
                }

                if (status == "in_progress" && startedAt == 0L)
                {
                    startedAt = nowMs;
                }
                else if ((status == "done" || status == "skipped") && startedAt > 0L && durationMs == 0L)
                {
                    long sumTracked = llmMs + coreToolMs + cmdMs + pluginMs;
                    long wallDur = ClampDuration(nowMs - startedAt);
                    durationMs = sumTracked > 0 ? Math.Max(sumTracked, wallDur) : wallDur;
                    subPhase = "已完成";
                }

                normalized.Add(new Dictionary<string, object>
                {
                    { "title", title },
                    { "status", status },
                    { "category", category },
                    { "categoryLabel", TranslateCategory(category) },
                    { "startedAtMs", startedAt },
                    { "durationMs", durationMs },
                    { "llmMs", llmMs },
                    { "coreToolMs", coreToolMs },
                    { "cmdMs", cmdMs },
                    { "pluginMs", pluginMs },
                    { "errorCount", errCnt },
                    { "toolCalls", toolCalls },
                    { "currentSubPhase", subPhase }
                });
            }
            state["steps"] = normalized;
        }

        private static void RecomputeEta(Dictionary<string, object> state, Dictionary<string, object> ewma, long nowMs)
        {
            string status = GetStr(state, "status", "running");
            long activeElapsedMs = GetLong(state, "activeElapsedMs", 0L);
            double elapsedSec = activeElapsedMs / 1000.0;
            long consecutiveErrors = GetLong(state, "consecutiveErrors", 0L);

            if (status == "completed")
            {
                int doneElapsed = (int)Math.Round(elapsedSec);
                state["eta"] = new Dictionary<string, object>
                {
                    { "progressPercent", 100 },
                    { "elapsedSec", doneElapsed },
                    { "etaMinSec", 0 },
                    { "etaMaxSec", 0 },
                    { "totalMinSec", doneElapsed },
                    { "totalMaxSec", doneElapsed },
                    { "confidence", "high" },
                    { "mode", "completed" },
                    { "phaseLabel", "已完成" },
                    { "progressBar", RenderBar(100, 16) }
                };
                return;
            }

            var steps = state.ContainsKey("steps") ? state["steps"] as ArrayList : null;
            if (steps != null && steps.Count > 0)
            {
                // Tier 1: Step-weighted progressive estimation
                double completedActualSec = 0.0;
                double completedExpectedSec = 0.0;
                int doneCount = 0;
                int totalCount = steps.Count;
                string activeStepTitle = "";

                foreach (object item in steps)
                {
                    var s = item as Dictionary<string, object>;
                    if (s == null) continue;
                    string st = GetStr(s, "status", "pending");
                    string cat = GetStr(s, "category", "default");
                    double priorMean = GetCategoryPriorMean(cat, ewma);

                    if (st == "done" || st == "skipped")
                    {
                        doneCount++;
                        double durSec = GetLong(s, "durationMs", 0L) / 1000.0;
                        if (durSec > 1.0)
                        {
                            completedActualSec += durSec;
                            completedExpectedSec += priorMean;
                        }
                    }
                }

                double velocity = 1.0;
                if (completedExpectedSec > 5.0 && completedActualSec > 1.0)
                {
                    velocity = Math.Max(0.5, Math.Min(2.5, completedActualSec / completedExpectedSec));
                }

                double remMeanSec = 0.0;
                double remP80Sec = 0.0;
                double weightedDone = 0.0;
                double weightedTotal = 0.0;

                foreach (object item in steps)
                {
                    var s = item as Dictionary<string, object>;
                    if (s == null) continue;
                    string st = GetStr(s, "status", "pending");
                    string cat = GetStr(s, "category", "default");
                    double priorMean = GetCategoryPriorMean(cat, ewma) * velocity;
                    double priorP80 = priorMean * 1.85;
                    s["expectedSec"] = (int)Math.Max(5, Math.Round(priorMean));
                    weightedTotal += priorMean;

                    if (st == "done" || st == "skipped")
                    {
                        weightedDone += priorMean;
                    }
                    else if (st == "in_progress")
                    {
                        if (string.IsNullOrEmpty(activeStepTitle))
                            activeStepTitle = GetStr(s, "title", "");
                        long stStart = GetLong(s, "startedAtMs", nowMs);
                        double stElapsed = Math.Min(elapsedSec, Math.Max(0.0, (nowMs - stStart) / 1000.0));
                        double curRemMean = stElapsed < priorMean
                            ? (priorMean - stElapsed)
                            : Math.Max(8.0, Math.Min(45.0, stElapsed * 0.35));
                        double curRemP80 = Math.Max(curRemMean * 1.6, priorP80 - stElapsed * 0.5);
                        remMeanSec += curRemMean;
                        remP80Sec += curRemP80;
                        weightedDone += Math.Min(priorMean * 0.85, stElapsed);
                    }
                    else
                    {
                        remMeanSec += priorMean;
                        remP80Sec += priorP80;
                    }
                }

                if (consecutiveErrors > 0)
                {
                    remMeanSec += 20.0 * consecutiveErrors;
                    remP80Sec += 45.0 * consecutiveErrors;
                }

                int pct = weightedTotal > 0.1
                    ? (int)Math.Round((weightedDone / weightedTotal) * 100.0)
                    : (doneCount * 100 / Math.Max(1, totalCount));
                pct = Math.Max(5, Math.Min(95, pct));

                string confidence = (doneCount >= 2 && consecutiveErrors == 0) ? "high" : "medium";
                string phaseLabel = !string.IsNullOrEmpty(activeStepTitle)
                    ? string.Format("{0}/{1} · {2}", Math.Min(totalCount, doneCount + 1), totalCount, activeStepTitle)
                    : string.Format("已完成 {0}/{1} 步", doneCount, totalCount);

                int etaMin = (int)Math.Max(5, Math.Round(remMeanSec * 0.85));
                int etaMax = (int)Math.Max(10, Math.Round(remP80Sec));
                int elapInt = (int)Math.Round(elapsedSec);

                state["eta"] = new Dictionary<string, object>
                {
                    { "progressPercent", pct },
                    { "elapsedSec", elapInt },
                    { "etaMinSec", etaMin },
                    { "etaMaxSec", etaMax },
                    { "totalMinSec", elapInt + etaMin },
                    { "totalMaxSec", elapInt + etaMax },
                    { "confidence", confidence },
                    { "velocityFactor", Math.Round(velocity, 2) },
                    { "doneSteps", doneCount },
                    { "totalSteps", totalCount },
                    { "mode", "step_weighted" },
                    { "phaseLabel", phaseLabel },
                    { "progressBar", RenderBar(pct, 16) }
                };
                return;
            }

            // Tier 2: Trajectory State Machine + Survival Fallback (when update_steps is absent)
            string modelName = GetStr(state, "modelName", "auto");
            double expectedTurnSec = GetEwmaValue(ewma, "turn_total:" + modelName, 75.0);
            string inferredPhase = InferTrajectoryPhase(state);

            double remSurvivalMean = elapsedSec < expectedTurnSec * 0.85
                ? (expectedTurnSec - elapsedSec)
                : Math.Max(12.0, elapsedSec * 0.40);
            double remSurvivalP80 = remSurvivalMean * 1.9 + (consecutiveErrors * 35.0);

            int fallbackPct = (int)Math.Round((elapsedSec / (elapsedSec + remSurvivalMean)) * 100.0);
            fallbackPct = Math.Max(8, Math.Min(90, fallbackPct));
            string fallbackConf = "low";

            // Override percent if external sub-step progress was reported
            var ext = GetDict(state, "externalProgress");
            if (ext != null && ext.ContainsKey("percent"))
            {
                int extPct = (int)GetLong(ext, "percent", fallbackPct);
                fallbackPct = Math.Max(5, Math.Min(98, extPct));
                inferredPhase = GetStr(ext, "label", inferredPhase);
                fallbackConf = "medium";
            }

            int fbMin = (int)Math.Max(5, Math.Round(remSurvivalMean * 0.8));
            int fbMax = (int)Math.Max(15, Math.Round(remSurvivalP80));
            int fbElapsed = (int)Math.Round(elapsedSec);

            state["eta"] = new Dictionary<string, object>
            {
                { "progressPercent", fallbackPct },
                { "elapsedSec", fbElapsed },
                { "etaMinSec", fbMin },
                { "etaMaxSec", fbMax },
                { "totalMinSec", fbElapsed + fbMin },
                { "totalMaxSec", fbElapsed + fbMax },
                { "confidence", fallbackConf },
                { "mode", "trajectory_survival" },
                { "phaseLabel", inferredPhase },
                { "progressBar", RenderBar(fallbackPct, 16) }
            };
        }

        private static string BuildOptionalMilestoneMarkdown(Dictionary<string, object> state, int invNum, JavaScriptSerializer serializer)
        {
            var eta = GetDict(state, "eta");
            if (eta == null || eta.Count == 0) return "{}";

            string mode = GetStr(eta, "mode", "");
            long elapsedSec = GetLong(state, "activeElapsedMs", 0L) / 1000L;

            string milestoneKey = "";
            if (mode == "step_weighted")
            {
                int doneSteps = (int)GetLong(eta, "doneSteps", 0L);
                int totalSteps = (int)GetLong(eta, "totalSteps", 0L);
                if (totalSteps > 0 && invNum > 0)
                {
                    milestoneKey = string.Format("step:{0}/{1}", doneSteps, totalSteps);
                }
            }
            else if (elapsedSec >= 45)
            {
                // For long unstructured tasks, emit at 45s bucket intervals
                milestoneKey = string.Format("time:{0}", elapsedSec / 45);
            }

            if (string.IsNullOrEmpty(milestoneKey)) return "{}";
            string prevKey = GetStr(state, "lastRenderedMilestoneKey", "");
            if (milestoneKey == prevKey) return "{}";

            state["lastRenderedMilestoneKey"] = milestoneKey;

            int pct = (int)GetLong(eta, "progressPercent", 10L);
            string bar = GetStr(eta, "progressBar", RenderBar(pct, 16));
            string phase = GetStr(eta, "phaseLabel", "执行中");
            int minSec = (int)GetLong(eta, "etaMinSec", 15L);
            int maxSec = (int)GetLong(eta, "etaMaxSec", 45L);
            int totMinSec = (int)GetLong(eta, "totalMinSec", elapsedSec + minSec);
            int totMaxSec = (int)GetLong(eta, "totalMaxSec", elapsedSec + maxSec);
            string conf = TranslateConfidence(GetStr(eta, "confidence", "medium"));
            string statusIcon = GetStr(state, "status", "running") == "retrying" ? "⚠️" : "⏳";

            string markdown = string.Format(
                "{0} **任务进度** `{1}` **{2}%** ({3}) · 已耗时 **{4}** / 预计总耗时 **~{5}–{6}** · 剩余 **~{7}–{8}** *(置信度: {9})*",
                statusIcon,
                bar,
                pct,
                phase,
                FormatDuration((int)elapsedSec),
                FormatDuration(totMinSec),
                FormatDuration(totMaxSec),
                FormatDuration(minSec),
                FormatDuration(maxSec),
                conf
            );

            // Inject zero-token user_markdown: model receives empty systemMessage ("")
            var result = new Dictionary<string, object>
            {
                {
                    "injectSteps", new object[]
                    {
                        new Dictionary<string, object>
                        {
                            {
                                "systemMessage", new Dictionary<string, object>
                                {
                                    { "systemMessage", "" },
                                    {
                                        "metadata", new Dictionary<string, object>
                                        {
                                            { "user_markdown", markdown }
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            };
            return serializer.Serialize(result);
        }

        private static string ClassifyStepCategory(string title)
        {
            string lower = (title ?? "").ToLowerInvariant();
            string[] verifyKw = { "测试", "构建", "编译", "验证", "仿真", "求解", "检查", "test", "build", "compile", "verify", "lint", "fea", "sim" };
            foreach (string k in verifyKw) if (lower.Contains(k)) return "verification";

            string[] deployKw = { "部署", "推送", "发布", "打包", "deploy", "push", "publish", "release" };
            foreach (string k in deployKw) if (lower.Contains(k)) return "deployment";

            string[] codeKw = { "编写", "实现", "修改", "重构", "创建", "设计", "开发", "初始化", "implement", "write", "edit", "refactor", "create", "author", "scaffold" };
            foreach (string k in codeKw) if (lower.Contains(k)) return "coding";

            string[] resKw = { "调研", "探索", "分析", "读取", "检索", "research", "inspect", "explore", "analyze", "search", "read" };
            foreach (string k in resKw) if (lower.Contains(k)) return "research";

            return "default";
        }

        private static double GetCategoryPriorMean(string category, Dictionary<string, object> ewma)
        {
            double fallback = 25.0;
            if (category == "research") fallback = 18.0;
            else if (category == "coding") fallback = 35.0;
            else if (category == "verification") fallback = 45.0;
            else if (category == "deployment") fallback = 28.0;
            return GetEwmaValue(ewma, "cat:" + category, fallback);
        }

        private static string ClassifyPluginOrToolBucket(string toolName)
        {
            if (string.IsNullOrEmpty(toolName)) return "Core Tools";
            if (toolName == "run_command") return "Shell & Commands";
            if (toolName == "invoke_subagent" || toolName == "run_workflow") return "Subagents & Workflows";
            if (toolName.StartsWith("mcp_"))
            {
                string rest = toolName.Substring(4);
                int idx = rest.IndexOf('_');
                string plugin = idx > 0 ? rest.Substring(0, idx) : rest;
                return "Plugin: " + plugin;
            }
            return "Core Tools";
        }

        private static string DescribeToolActivity(string toolName, Dictionary<string, object> args)
        {
            if (toolName == "run_command")
            {
                string summary = GetStr(args, "toolSummary", "");
                return !string.IsNullOrEmpty(summary) ? ("执行命令: " + summary) : "执行终端命令";
            }
            if (toolName.StartsWith("mcp_"))
            {
                return "调用插件工具: " + toolName.Substring(4);
            }
            return "调用工具: " + toolName;
        }

        private static string BuildToolEwmaKey(string toolName, Dictionary<string, object> args)
        {
            if (toolName == "run_command" && args != null)
            {
                string cmd = GetStr(args, "CommandLine", "").Trim();
                int sp = cmd.IndexOf(' ');
                string head = (sp > 0 ? cmd.Substring(0, sp) : cmd).ToLowerInvariant();
                if (!string.IsNullOrEmpty(head)) return "cmd:" + head;
            }
            return "tool:" + toolName;
        }

        private static string InferTrajectoryPhase(Dictionary<string, object> state)
        {
            var recent = state.ContainsKey("recentTools") ? state["recentTools"] as ArrayList : null;
            if (recent == null || recent.Count == 0) return "规划与推理期";
            string last = Convert.ToString(recent[recent.Count - 1]);
            if (last == "run_command" || last.Contains("test") || last.Contains("fea")) return "构建与验证期";
            if (last == "write_file" || last == "edit_file") return "代码编写与修改期";
            if (last.StartsWith("mcp_")) return "插件协同执行期";
            return "上下文探索与调研期";
        }

        private static string RenderBar(int pct, int width)
        {
            int filled = (int)Math.Round((pct / 100.0) * width);
            filled = Math.Max(0, Math.Min(width, filled));
            return new string('\u2588', filled) + new string('\u2591', width - filled);
        }

        private static string FormatDuration(int totalSec)
        {
            if (totalSec < 60) return totalSec + "s";
            int m = totalSec / 60;
            int s = totalSec % 60;
            return s > 0 ? string.Format("{0}m {1}s", m, s) : string.Format("{0}m", m);
        }

        private static string TranslateConfidence(string c)
        {
            if (c == "high") return "高";
            if (c == "low") return "低";
            return "中";
        }

        private static string TranslateCategory(string cat)
        {
            if (cat == "research") return "调研探索";
            if (cat == "coding") return "编码实现";
            if (cat == "verification") return "构建测试";
            if (cat == "deployment") return "部署发布";
            return "通用执行";
        }

        private static void AttributeToActiveStep(Dictionary<string, object> state, string field, long durMs, string subPhase, bool isError)
        {
            var steps = state.ContainsKey("steps") ? state["steps"] as ArrayList : null;
            if (steps == null || steps.Count == 0) return;
            foreach (object item in steps)
            {
                var s = item as Dictionary<string, object>;
                if (s != null && GetStr(s, "status", "") == "in_progress")
                {
                    s[field] = GetLong(s, field, 0L) + durMs;
                    if (field != "llmMs") s["toolCalls"] = GetLong(s, "toolCalls", 0L) + 1L;
                    if (isError) s["errorCount"] = GetLong(s, "errorCount", 0L) + 1L;
                    s["currentSubPhase"] = subPhase;
                    break;
                }
            }
        }

        private static Dictionary<string, object> CreateInitialState(string convId, string modelName, long nowMs)
        {
            return new Dictionary<string, object>
            {
                { "conversationId", convId },
                { "modelName", modelName },
                { "startedAtMs", nowMs },
                { "turnStartedAtMs", nowMs },
                { "updatedAtMs", nowMs },
                { "activeElapsedMs", 0L },
                { "status", "running" },
                { "currentActivity", "初始化会话" },
                { "invocationCount", 0L },
                { "toolCallCount", 0L },
                { "llmTotalMs", 0L },
                { "toolTotalMs", 0L },
                { "errorCount", 0L },
                { "consecutiveErrors", 0L },
                { "pluginBreakdownMs", new Dictionary<string, object>() },
                { "steps", new ArrayList() },
                { "recentTools", new ArrayList() },
                { "lastRenderedMilestoneKey", "" }
            };
        }

        private static void AddBucketMs(Dictionary<string, object> state, string bucket, long durMs)
        {
            var bd = GetDict(state, "pluginBreakdownMs");
            if (bd == null)
            {
                bd = new Dictionary<string, object>();
                state["pluginBreakdownMs"] = bd;
            }
            bd[bucket] = GetLong(bd, bucket, 0L) + durMs;
        }

        private static void UpdateRecentTools(Dictionary<string, object> state, string toolName)
        {
            var arr = state.ContainsKey("recentTools") ? state["recentTools"] as ArrayList : null;
            if (arr == null) arr = new ArrayList();
            arr.Add(toolName);
            while (arr.Count > 8) arr.RemoveAt(0);
            state["recentTools"] = arr;
        }

        private static void UpdateEwma(Dictionary<string, object> ewma, string key, double sampleSec)
        {
            if (sampleSec <= 0.05 || sampleSec > 3600.0) return;
            double alpha = 0.3;
            if (ewma.ContainsKey(key))
            {
                double prev = Convert.ToDouble(ewma[key]);
                ewma[key] = Math.Round(alpha * sampleSec + (1.0 - alpha) * prev, 3);
            }
            else
            {
                ewma[key] = Math.Round(sampleSec, 3);
            }
        }

        private static double GetEwmaValue(Dictionary<string, object> ewma, string key, double fallback)
        {
            if (ewma != null && ewma.ContainsKey(key))
            {
                try { return Convert.ToDouble(ewma[key]); } catch { }
            }
            return fallback;
        }

        private static string ResolveDataDir(string artifactDir)
        {
            string pluginData = Environment.GetEnvironmentVariable("PLUGIN_DATA");
            if (!string.IsNullOrWhiteSpace(pluginData)) return pluginData;
            string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(localApp)) return Path.Combine(localApp, "antigravity-task-eta");
            if (!string.IsNullOrWhiteSpace(artifactDir)) return Path.Combine(artifactDir, "scratch", "task-eta");
            return Path.Combine(Path.GetTempPath(), "antigravity-task-eta");
        }

        private static string SanitizeId(string id)
        {
            if (string.IsNullOrWhiteSpace(id)) return "default";
            var sb = new StringBuilder();
            foreach (char c in id)
            {
                if (char.IsLetterOrDigit(c) || c == '-' || c == '_') sb.Append(c);
            }
            return sb.Length > 0 ? sb.ToString() : "default";
        }

        private static long ClampDuration(long durMs)
        {
            if (durMs < 0L) return 0L;
            if (durMs > IdleGapCapMs) return IdleGapCapMs;
            return durMs;
        }

        private static Dictionary<string, object> LoadJsonDict(string path, JavaScriptSerializer serializer)
        {
            try
            {
                if (File.Exists(path))
                {
                    string txt = File.ReadAllText(path, Encoding.UTF8);
                    var d = serializer.Deserialize<Dictionary<string, object>>(txt);
                    if (d != null) return d;
                }
            }
            catch { }
            return new Dictionary<string, object>();
        }

        private static void SaveJsonAtomically(string path, Dictionary<string, object> data, JavaScriptSerializer serializer)
        {
            try
            {
                string tmp = path + ".tmp";
                File.WriteAllText(tmp, serializer.Serialize(data), new UTF8Encoding(false));
                if (File.Exists(path)) File.Delete(path);
                File.Move(tmp, path);
            }
            catch { }
        }

        private static string GetStr(Dictionary<string, object> d, string key, string def)
        {
            if (d != null && d.ContainsKey(key) && d[key] != null)
                return Convert.ToString(d[key]);
            return def;
        }

        private static long GetLong(Dictionary<string, object> d, string key, long def)
        {
            if (d != null && d.ContainsKey(key) && d[key] != null)
            {
                try { return Convert.ToInt64(d[key]); } catch { }
            }
            return def;
        }

        private static Dictionary<string, object> GetDict(Dictionary<string, object> d, string key)
        {
            if (d != null && d.ContainsKey(key))
                return d[key] as Dictionary<string, object>;
            return null;
        }
    }
}
