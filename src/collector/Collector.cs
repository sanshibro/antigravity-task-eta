using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace AntigravityTaskEta
{
    // Task ETA 2.0 Fact-Only Lifecycle Hook Collector (Zero Default Agent Intrusion, Cross-Process Atomic Mutex, Immutable Checkpoints)
    public static class Collector
    {
        private const long ForegroundGapCapMs = 14400000L;   // 4h max foreground single gap
        private const long BackgroundGapCapMs = 86400000L;   // 24h max overnight scheduled/background wakeup gap
        private const long StalePausedResetMs = 600000L;     // 10m expiry for paused_unfinished steps (eliminates 8.2h carry-over bug!)

        public static int Main(string[] args)
        {
            Console.OutputEncoding = new UTF8Encoding(false);

            if (args != null && args.Length > 0)
            {
                if (args[0] == "--build-corpus") return RunCliBuildCorpus(args);
                if (args[0] == "--eval-v2") return RunCliEvalV2(args);
                if (args[0] == "--train-history") return RunCliTrainHistory(args);
            }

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
                string evt = GetStr(payload, "hookEventName", "");
                if (evt == "PreToolUse") WriteUtf8Line("{\"decision\":\"allow\"}");
                else if (evt == "Stop") WriteUtf8Line("{\"decision\":\"stop\"}");
                else WriteUtf8Line("{}");
            }
            return 0;
        }

        private static int RunCliBuildCorpus(string[] args)
        {
            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string brainDir = Path.Combine(userProfile, ".gemini", "antigravity", "brain");
            string dataDir = ResolveDataDir("");
            for (int i = 1; i < args.Length; i++)
            {
                if (args[i] == "--brain-dir" && i + 1 < args.Length) brainDir = args[++i];
                else if (args[i] == "--data-dir" && i + 1 < args.Length) dataDir = args[++i];
            }
            var serializer = new JavaScriptSerializer { MaxJsonLength = 32 * 1024 * 1024 };
            var res = CorpusExtractor.BuildAndSaveCorpus(brainDir, dataDir, serializer);
            res.Remove("missions");
            WriteUtf8Line(serializer.Serialize(res));
            return 0;
        }

        private static int RunCliEvalV2(string[] args)
        {
            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string brainDir = Path.Combine(userProfile, ".gemini", "antigravity", "brain");
            string dataDir = ResolveDataDir("");
            string outReport = "";
            for (int i = 1; i < args.Length; i++)
            {
                if (args[i] == "--brain-dir" && i + 1 < args.Length) brainDir = args[++i];
                else if (args[i] == "--data-dir" && i + 1 < args.Length) dataDir = args[++i];
                else if (args[i] == "--out-report" && i + 1 < args.Length) outReport = args[++i];
            }
            var serializer = new JavaScriptSerializer { MaxJsonLength = 32 * 1024 * 1024 };
            var report = CorpusExtractor.RunFullV2Evaluation(brainDir, dataDir, outReport, serializer);
            WriteUtf8Line(serializer.Serialize(report));
            return 0;
        }

        private static int RunCliTrainHistory(string[] args)
        {
            // Keep backwards compatibility while ALSO refreshing V2 survival_corpus.json!
            RunCliBuildCorpus(args);
            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string brainDir = Path.Combine(userProfile, ".gemini", "antigravity", "brain");
            string dataDir = ResolveDataDir("");
            string outReport = "";
            for (int i = 1; i < args.Length; i++)
            {
                if (args[i] == "--brain-dir" && i + 1 < args.Length) brainDir = args[++i];
                else if (args[i] == "--data-dir" && i + 1 < args.Length) dataDir = args[++i];
                else if (args[i] == "--out-report" && i + 1 < args.Length) outReport = args[++i];
            }
            var serializer = new JavaScriptSerializer { MaxJsonLength = 32 * 1024 * 1024 };
            var report = SupervisedEtaEngine.TrainAndEvaluateFromHistory(
                brainDir, dataDir, outReport, ClassifyStepCategory, GetRawCategoryFallback, serializer);
            WriteUtf8Line(serializer.Serialize(report));
            return 0;
        }

        private static void WriteUtf8Line(string text)
        {
            byte[] bytes = new UTF8Encoding(false).GetBytes((text ?? "{}") + "\n");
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
            string rootConvId = SanitizeId(GetStr(payload, "rootConversationId", GetStr(payload, "parentConversationId", "")));
            if (rootConvId == "default") rootConvId = "";
            string hookEvent = GetStr(payload, "hookEventName", "");
            string modelName = GetStr(payload, "modelName", "auto");
            string artifactDir = GetStr(payload, "artifactDirectoryPath", "");
            string lastUserInput = GetStr(payload, "lastUserInput", "").Trim();
            bool hasExplicitInvNum = payload.ContainsKey("invocationNum") && payload["invocationNum"] != null;
            int invNum = (int)GetLong(payload, "invocationNum", 0L);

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

            // Read transcript tail outside lock (read-only FileShare.ReadWrite | FileShare.Delete, 512 KiB complete-line scan)
            string transcriptPath = TranscriptTailReader.ResolveTranscriptPath(payload, convId);
            TranscriptTelemetry tel = TranscriptTailReader.InspectTail(transcriptPath, serializer);

            var corpus = SurvivalEtaEngine.LoadCorpusCached(dataDir, serializer);
            var ewmaUpdates = new List<KeyValuePair<string, double>>();
            Dictionary<string, object> ledgerToAppend = null;
            Dictionary<string, object> evalLedgerToAppend = null;
            string outputJson = "{}";

            // Entire state/<convId>.json Read-Modify-Write protected by cross-process named Mutex!
            AtomicFileStore.WithFileLock(statePath, 4000, () =>
            {
                var state = AtomicFileStore.ReadJsonSafe(statePath, serializer);
                if (state.Count == 0 || hookEvent == "SessionStart")
                {
                    state = CreateInitialState(convId, rootConvId, modelName, nowMs, lastUserInput, tel);
                }

                state["engineVersion"] = AtomicFileStore.EngineVersion;
                state["modelName"] = modelName;
                if (!string.IsNullOrEmpty(rootConvId)) state["rootConversationId"] = rootConvId;
                if (!string.IsNullOrEmpty(transcriptPath)) state["transcriptPath"] = transcriptPath;

                // 1. Check exact mission unit boundary BEFORE accumulating elapsed delta!
                if (hookEvent == "PreInvocation" && invNum == 0)
                {
                    if (ShouldStartNewMission(state, lastUserInput, nowMs, hasExplicitInvNum, tel))
                    {
                        ResetStateForNewMission(state, nowMs, lastUserInput, tel);
                    }
                    else
                    {
                        state["turnStartedAtMs"] = nowMs;
                        string curSt = GetStr(state, "status", "running");
                        if (curSt == "background_running" || curSt == "paused_unfinished" || curSt == "waiting_user" || curSt == "completed")
                        {
                            long prevUp = GetLong(state, "updatedAtMs", nowMs);
                            if (curSt == "background_running" && GetBool(state, "backgroundActive", false) && nowMs > prevUp)
                            {
                                long bgDelta = Math.Min(BackgroundGapCapMs, nowMs - prevUp);
                                state["activeElapsedMs"] = GetLong(state, "activeElapsedMs", 0L) + bgDelta;
                                state["backgroundElapsedMs"] = GetLong(state, "backgroundElapsedMs", 0L) + bgDelta;
                                AttributeToActiveStep(state, "cmdMs", bgDelta, "后台长任务执行", false);
                            }
                            else if ((curSt == "waiting_user" || curSt == "paused_unfinished") && nowMs > prevUp)
                            {
                                state["userWaitElapsedMs"] = GetLong(state, "userWaitElapsedMs", 0L) + Math.Min(BackgroundGapCapMs, nowMs - prevUp);
                            }
                            state["status"] = "running";
                            state["updatedAtMs"] = nowMs;
                        }
                        if (!string.IsNullOrEmpty(lastUserInput))
                        {
                            state["lastUserInput"] = lastUserInput;
                        }
                    }
                }

                // 2. Sync cited attachments & sustained target duration for current mission
                if (tel != null && tel.LatestUserStepIndex >= (int)GetLong(state, "missionStartUserStepIndex", -1L))
                {
                    state["latestUserStepIndex"] = tel.LatestUserStepIndex;
                    if (tel.LatestUserHasAttachment) state["hasCitedAttachment"] = true;
                    if (tel.LatestUserHasHeavyMedia) state["hasHeavyMedia"] = true;
                    if (tel.LatestModelContextTokens > 0L) state["latestContextTokens"] = tel.LatestModelContextTokens;
                }
                if (!string.IsNullOrEmpty(lastUserInput))
                {
                    bool pAtt, pHeavy;
                    TranscriptTailReader.DetectCitedAttachmentsInSingleTurn(lastUserInput, false, out pAtt, out pHeavy);
                    if (pAtt) state["hasCitedAttachment"] = true;
                    if (pHeavy) state["hasHeavyMedia"] = true;

                    int sustainedSec, mediaSec;
                    ExplicitTargetParser.ParsePromptDurations(lastUserInput, out sustainedSec, out mediaSec);
                    if (mediaSec > 0) state["mentionedMediaDurationSec"] = mediaSec;
                    if (sustainedSec > 0 && sustainedSec > (int)GetLong(state, "explicitTargetSec", 0L))
                    {
                        state["explicitTargetSec"] = (long)sustainedSec;
                        state["promptExplicitTargetSec"] = (long)sustainedSec;
                        state["explicitTargetIsUpperBound"] = false;
                        state["explicitTargetSource"] = "user_prompt";
                    }

                    state["promptIntent"] = SurvivalEtaEngine.ClassifyPromptIntentAtT0(
                        lastUserInput,
                        GetBool(state, "hasCitedAttachment", false),
                        GetBool(state, "hasHeavyMedia", false));
                }

                // 3. Accumulate active vs background vs user-wait vs wall-clock time cleanly!
                long prevUpdated = GetLong(state, "updatedAtMs", nowMs);
                long deltaMs = Math.Max(0L, nowMs - prevUpdated);
                string prevStatus = GetStr(state, "status", "idle");
                bool bgActive = GetBool(state, "backgroundActive", false);

                if ((prevStatus == "running" || prevStatus == "retrying") && !(hookEvent == "PreInvocation" && invNum == 0))
                {
                    if (deltaMs <= ForegroundGapCapMs)
                    {
                        state["activeElapsedMs"] = GetLong(state, "activeElapsedMs", 0L) + deltaMs;
                        state["agentActiveMs"] = GetLong(state, "agentActiveMs", 0L) + deltaMs;
                    }
                }
                else if (bgActive && prevStatus == "background_running" && deltaMs <= BackgroundGapCapMs)
                {
                    state["activeElapsedMs"] = GetLong(state, "activeElapsedMs", 0L) + deltaMs;
                    state["backgroundElapsedMs"] = GetLong(state, "backgroundElapsedMs", 0L) + deltaMs;
                    AttributeToActiveStep(state, "cmdMs", deltaMs, "后台长任务执行", false);
                }
                else if (prevStatus == "waiting_user" && deltaMs <= BackgroundGapCapMs)
                {
                    // Frozen during human confirmation! Record in userWaitElapsedMs only.
                    state["userWaitElapsedMs"] = GetLong(state, "userWaitElapsedMs", 0L) + deltaMs;
                }

                long mStartMs = GetLong(state, "missionStartedAtMs", nowMs);
                state["wallClockMs"] = Math.Max(0L, nowMs - mStartMs);
                state["updatedAtMs"] = nowMs;
                state["lastHookAtMs"] = nowMs;

                // Optional external sub-step progress file (valid only within current missionStartedAtMs)
                string extPath = Path.Combine(extDir, convId + ".json");
                if (File.Exists(extPath))
                {
                    var extData = AtomicFileStore.ReadJsonSafe(extPath, serializer);
                    if (extData.Count > 0 && GetLong(extData, "updatedAtMs", 0L) >= mStartMs)
                        state["externalProgress"] = extData;
                    else
                        state["externalProgress"] = new Dictionary<string, object>();
                }

                long curActiveMs = GetLong(state, "activeElapsedMs", 0L);

                // 4. Pure Fact Recording per Lifecycle Event
                if (hookEvent == "SessionStart")
                {
                    state["status"] = "running";
                    AppendFactEvent(state, curActiveMs, nowMs, "SessionStart", "", "", true, 0L, null);
                    outputJson = "{}";
                }
                else if (hookEvent == "PreInvocation")
                {
                    if (GetStr(state, "status", "running") != "retrying") state["status"] = "running";
                    state["invocationCount"] = GetLong(state, "invocationCount", 0L) + 1L;
                    state["currentInvocationStartMs"] = nowMs;
                    state["currentActivity"] = "LLM 思考与规划中";
                    AppendFactEvent(state, curActiveMs, nowMs, "PreInvocation", "", "", true, 0L, null);

                    // Update live snapshot before optional opt-in markdown (default 100% OFF!)
                    RefreshStatePredictionAndCheckpoints(state, corpus, curActiveMs, false, nowMs);
                    outputJson = BuildOptionalMilestoneMarkdown(state, invNum, serializer);
                }
                else if (hookEvent == "PostInvocation")
                {
                    // Close LLM reasoning window ONLY if no PreToolUse already closed it (counted once!)
                    long startMs = GetLong(state, "currentInvocationStartMs", 0L);
                    long closedDur = 0L;
                    if (startMs > 0L)
                    {
                        closedDur = ClampDuration(nowMs - startMs, ForegroundGapCapMs);
                        state["llmTotalMs"] = GetLong(state, "llmTotalMs", 0L) + closedDur;
                        RecordPhaseLlmMs(state, closedDur);
                        AddBucketMs(state, "LLM Thinking", closedDur);
                        AttributeToActiveStep(state, "llmMs", closedDur, "LLM 推理回复", false);
                        ewmaUpdates.Add(new KeyValuePair<string, double>("model:" + modelName, closedDur / 1000.0));
                        state["currentInvocationStartMs"] = 0L;
                    }
                    state["completedResponsesCount"] = GetLong(state, "completedResponsesCount", 0L) + 1L;
                    AppendFactEvent(state, curActiveMs, nowMs, "PostInvocation", "", "", true, closedDur, null);
                    outputJson = "{}";
                }
                else if (hookEvent == "PreToolUse")
                {
                    string stBefore = GetStr(state, "status", "running");
                    if (stBefore == "waiting_user") stBefore = "running";
                    if (stBefore != "retrying") state["status"] = "running";

                    // Close LLM reasoning window at the FIRST PreToolUse of this invocation (never double-counted!)
                    long invStartMs = GetLong(state, "currentInvocationStartMs", 0L);
                    if (invStartMs > 0L)
                    {
                        long llmDurMs = ClampDuration(nowMs - invStartMs, ForegroundGapCapMs);
                        state["llmTotalMs"] = GetLong(state, "llmTotalMs", 0L) + llmDurMs;
                        RecordPhaseLlmMs(state, llmDurMs);
                        AddBucketMs(state, "LLM Thinking", llmDurMs);
                        AttributeToActiveStep(state, "llmMs", llmDurMs, "LLM 推理规划", false);
                        ewmaUpdates.Add(new KeyValuePair<string, double>("model:" + modelName, llmDurMs / 1000.0));
                        state["currentInvocationStartMs"] = 0L;
                    }

                    var toolCall = GetDict(payload, "toolCall");
                    string toolId = GetStr(toolCall, "id", "tool_" + (GetLong(state, "toolCallCount", 0L) + 1L));
                    string toolName = GetStr(toolCall, "name", "unknown_tool");
                    var toolArgs = GetDict(toolCall, "args");

                    state["toolCallCount"] = GetLong(state, "toolCallCount", 0L) + 1L;
                    if (!SurvivalEtaEngine.IsMetaTool(toolName))
                    {
                        state["workToolCount"] = GetLong(state, "workToolCount", 0L) + 1L;
                    }
                    state["currentToolName"] = toolName;
                    state["currentToolStartMs"] = nowMs;

                    var inFlight = GetDict(state, "inFlightTools") ?? new Dictionary<string, object>();
                    inFlight[toolId] = nowMs;
                    state["inFlightTools"] = inFlight;

                    state["currentActivity"] = DescribeToolActivity(toolName, toolArgs);

                    int addedTargetSec;
                    bool addedTargetUpper;
                    InspectToolForExplicitTarget(state, toolName, toolArgs, curActiveMs, out addedTargetSec, out addedTargetUpper);
                    string detectedWf = InspectToolForSkillWorkflow(state, toolName, toolArgs);
                    TrackParallelSubagentStart(state, toolName, toolId, toolArgs, nowMs);

                    if (toolName == "update_focus" && toolArgs != null)
                    {
                        IngestUpdateFocus(state, toolArgs);
                    }

                    Dictionary<string, object> extraFact = null;
                    if (toolName == "update_steps")
                    {
                        int dSt, tSt;
                        IngestUpdateSteps(state, toolArgs, ewmaUpdates, nowMs, out dSt, out tSt);
                        extraFact = new Dictionary<string, object>
                        {
                            { "doneSteps", dSt },
                            { "totalSteps", tSt }
                        };
                    }
                    if (!string.IsNullOrEmpty(detectedWf) || addedTargetSec > 0)
                    {
                        if (extraFact == null) extraFact = new Dictionary<string, object>();
                        if (!string.IsNullOrEmpty(detectedWf)) extraFact["skillWf"] = detectedWf;
                        if (addedTargetSec > 0)
                        {
                            extraFact["explicitTargetSec"] = addedTargetSec;
                            extraFact["targetIsUpperBound"] = addedTargetUpper;
                        }
                    }

                    if (toolName == "ask_question")
                    {
                        // Freeze progress percentage and pause active timer while waiting for human selection!
                        var prevEta = GetDict(state, "eta");
                        if (prevEta != null)
                        {
                            state["frozenProgressPercent"] = (int)GetLong(prevEta, "progressPercent", 10L);
                        }
                        state["status"] = "waiting_user";
                        state["currentActivity"] = "等待用户确认选项 (计时已暂停)";
                    }

                    AppendFactEvent(state, curActiveMs, nowMs, "PreToolUse", toolName, toolId, true, 0L, extraFact);
                    outputJson = "{\"decision\":\"allow\"}";
                }
                else if (hookEvent == "PostToolUse")
                {
                    var toolCall = GetDict(payload, "toolCall");
                    string toolId = GetStr(toolCall, "id", "default_tool_id");
                    string toolName = GetStr(toolCall, "name", GetStr(state, "currentToolName", "unknown_tool"));
                    var toolArgs = GetDict(toolCall, "args");
                    string errStr = GetStr(payload, "error", "");
                    bool hasErr = !string.IsNullOrEmpty(errStr);

                    long startMs = nowMs;
                    var inFlight = GetDict(state, "inFlightTools");
                    if (inFlight != null && inFlight.ContainsKey(toolId))
                    {
                        startMs = GetLong(inFlight, toolId, nowMs);
                        inFlight.Remove(toolId);
                    }
                    else if (GetLong(state, "currentToolStartMs", 0L) > 0L)
                    {
                        startMs = GetLong(state, "currentToolStartMs", nowMs);
                    }

                    long durMs = ClampDuration(nowMs - startMs, ForegroundGapCapMs);
                    if (toolName == "ask_question") durMs = 0L; // Never count human wait as tool latency!

                    TrackParallelSubagentFinish(state, toolName, toolId, payload);

                    if (toolName != "schedule" && toolName != "ask_question")
                    {
                        state["toolTotalMs"] = GetLong(state, "toolTotalMs", 0L) + durMs;
                        AddBucketMs(state, ClassifyPluginOrToolBucket(toolName), durMs);

                        string stepField = "coreToolMs";
                        string subPhase = "文件与上下文工具";
                        if (toolName == "run_command") { stepField = "cmdMs"; subPhase = "终端命令执行"; }
                        else if (toolName.StartsWith("mcp_") || toolName == "invoke_subagent" || toolName == "run_workflow")
                        {
                            stepField = "pluginMs";
                            subPhase = "插件与子代理协同";
                        }
                        if (hasErr) subPhase = "报错修复重试";
                        AttributeToActiveStep(state, stepField, durMs, subPhase, hasErr);

                        if (!SurvivalEtaEngine.IsMetaTool(toolName))
                        {
                            if (GetLong(state, "firstWorkToolDoneSec", -1L) < 0L)
                            {
                                state["firstWorkToolDoneSec"] = Math.Max(1L, curActiveMs / 1000L);
                            }

                            if (toolName == "edit_file" || toolName == "write_file")
                            {
                                state["editsCount"] = GetLong(state, "editsCount", 0L) + 1L;
                                state["cmdsAfterEditCount"] = 0L;
                            }
                            else if (toolName == "run_command")
                            {
                                state["heavyCallsCount"] = GetLong(state, "heavyCallsCount", 0L) + 1L;
                                if (GetLong(state, "editsCount", 0L) == 0L)
                                    state["searchProbeCount"] = GetLong(state, "searchProbeCount", 0L) + 1L;
                                else if (!hasErr)
                                    state["cmdsAfterEditCount"] = GetLong(state, "cmdsAfterEditCount", 0L) + 1L;
                            }
                            else if (toolName == "read_file" || toolName == "search_web")
                            {
                                if (GetLong(state, "editsCount", 0L) == 0L)
                                    state["searchProbeCount"] = GetLong(state, "searchProbeCount", 0L) + 1L;
                            }
                        }

                        ewmaUpdates.Add(new KeyValuePair<string, double>(BuildToolEwmaKey(toolName, toolArgs), durMs / 1000.0));
                    }

                    if (hasErr)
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

                    if (toolName == "update_focus" && toolArgs != null) IngestUpdateFocus(state, toolArgs);
                    if (toolName == "update_steps")
                    {
                        int dSt, tSt;
                        IngestUpdateSteps(state, toolArgs, ewmaUpdates, nowMs, out dSt, out tSt);
                    }

                    UpdateRecentTools(state, toolName);
                    if (inFlight == null || inFlight.Count == 0) state["currentToolStartMs"] = 0L;

                    AppendFactEvent(state, curActiveMs, nowMs, "PostToolUse", toolName, toolId, !hasErr, durMs, null);
                    outputJson = "{}";
                }
                else if (hookEvent == "Stop")
                {
                    string reason = GetStr(payload, "terminationReason", "NO_TOOL_CALL");
                    bool fullyIdle = GetBool(payload, "fullyIdle", true);
                    bool launchedBg = GetBool(state, "launchedBackgroundJob", false);
                    bool hasBlockingChild = HasActiveBlockingChildSubagent(state);
                    bool hasUnfinished = HasUnfinishedSteps(state);

                    state["terminationReason"] = reason;
                    state["currentInvocationStartMs"] = 0L;
                    state["currentToolStartMs"] = 0L;
                    state["inFlightTools"] = new Dictionary<string, object>();

                    if (reason == "USER_CANCELED" || reason == "ERROR" || reason.StartsWith("MAX_"))
                    {
                        var prevEta = GetDict(state, "eta");
                        if (prevEta != null) state["frozenProgressPercent"] = (int)GetLong(prevEta, "progressPercent", 10L);
                        state["backgroundActive"] = false;
                        state["launchedBackgroundJob"] = false;
                        state["status"] = reason == "USER_CANCELED" ? "canceled" : "stopped_error";
                        state["currentActivity"] = reason == "USER_CANCELED" ? "已由用户手动停止" : ("异常终止: " + reason);
                        MarkActiveStepStopped(state, reason == "USER_CANCELED" ? "已手动停止" : "异常中断");
                    }
                    else if (!fullyIdle && (launchedBg || hasBlockingChild))
                    {
                        state["backgroundActive"] = true;
                        state["status"] = "background_running";
                        state["currentActivity"] = hasBlockingChild ? "等待并行子代理执行完成" : "后台任务 / 定时巡检持续运行中";
                    }
                    else if (hasUnfinished)
                    {
                        var prevEta = GetDict(state, "eta");
                        if (prevEta != null) state["frozenProgressPercent"] = (int)GetLong(prevEta, "progressPercent", 10L);
                        state["backgroundActive"] = false;
                        state["status"] = "paused_unfinished";
                        state["currentActivity"] = "阶段已暂停（等待继续指令）";
                    }
                    else
                    {
                        state["backgroundActive"] = false;
                        state["launchedBackgroundJob"] = false;
                        state["status"] = "completed";
                        state["currentActivity"] = "整场任务已完成";
                    }

                    AppendFactEvent(state, curActiveMs, nowMs, "Stop", reason, "", state["status"].ToString() == "completed", 0L, null);
                    bool isDone = GetStr(state, "status", "") == "completed";
                    RefreshStatePredictionAndCheckpoints(state, corpus, curActiveMs, isDone, nowMs);

                    if (isDone)
                    {
                        long actualActiveSec = Math.Max(1L, curActiveMs / 1000L);
                        ledgerToAppend = BuildLegacyAccuracyEntry(state, actualActiveSec, nowMs);
                        evalLedgerToAppend = BuildImmutableMissionEvalEntry(state, actualActiveSec, nowMs);
                    }

                    AtomicFileStore.WriteJsonAtomicUnlocked(statePath, state, serializer);
                    outputJson = "{\"decision\":\"stop\"}";
                    return;
                }

                if (hookEvent != "PreInvocation")
                {
                    RefreshStatePredictionAndCheckpoints(state, corpus, curActiveMs, false, nowMs);
                }

                AtomicFileStore.WriteJsonAtomicUnlocked(statePath, state, serializer);
            });

            if (ewmaUpdates.Count > 0)
            {
                AtomicFileStore.WithFileLock(ewmaPath, 2500, () =>
                {
                    var ewma = AtomicFileStore.ReadJsonSafe(ewmaPath, serializer);
                    for (int i = 0; i < ewmaUpdates.Count; i++)
                    {
                        UpdateEwma(ewma, ewmaUpdates[i].Key, ewmaUpdates[i].Value);
                    }
                    AtomicFileStore.WriteJsonAtomicUnlocked(ewmaPath, ewma, serializer);
                });
            }

            if (ledgerToAppend != null)
            {
                AtomicFileStore.AppendJsonLineSafe(Path.Combine(historyDir, "accuracy_log.jsonl"), ledgerToAppend, serializer);
            }
            if (evalLedgerToAppend != null)
            {
                AtomicFileStore.AppendJsonLineSafe(Path.Combine(historyDir, "mission_eval_ledger.jsonl"), evalLedgerToAppend, serializer);
            }

            // Only update _latest.json for top-level conversations so background subagents don't hijack the user's main dashboard tab!
            if (string.IsNullOrEmpty(rootConvId) || rootConvId == convId)
            {
                AtomicFileStore.WriteJsonAtomic(activePointerPath, new Dictionary<string, object>
                {
                    { "latestConversationId", convId },
                    { "updatedAtMs", nowMs }
                }, serializer);
            }

            return outputJson;
        }

        private static bool ShouldStartNewMission(
            Dictionary<string, object> state,
            string newUserInput,
            long nowMs,
            bool hasExplicitInvNum,
            TranscriptTelemetry tel)
        {
            if (GetLong(state, "invocationCount", 0L) == 0L && GetLong(state, "toolCallCount", 0L) == 0L)
                return false;

            string prevSt = GetStr(state, "status", "");
            bool bgActive = GetBool(state, "backgroundActive", false);
            long prevUpdated = GetLong(state, "updatedAtMs", nowMs);
            long idleGapMs = Math.Max(0L, nowMs - prevUpdated);

            // 1. Active background task / schedule wakeup (including overnight 8h+ wakeup): preserve mission!
            if (bgActive && prevSt == "background_running")
            {
                int savedStep = (int)GetLong(state, "missionStartUserStepIndex", -1L);
                // Unless user explicitly typed a brand-new USER_INPUT step while background job was sleeping
                if (tel != null && savedStep >= 0 && tel.LatestUserStepIndex > savedStep && !string.IsNullOrEmpty(newUserInput) && newUserInput != GetStr(state, "lastUserInput", ""))
                {
                    return true;
                }
                return false;
            }

            // 2. Previous mission finished (completed / canceled / stopped_error):
            // ALWAYS start a new mission on next PreInvocation(invNum=0), EVEN IF user sends the exact same prompt text twice!
            if (prevSt == "completed" || prevSt == "canceled" || prevSt == "stopped_error")
            {
                return true;
            }

            // 3. Cancel-then-immediate-restart detection (when Antigravity skipped Stop hook on mid-stream user cancel!):
            int missionUserStep = (int)GetLong(state, "missionStartUserStepIndex", -1L);
            if (tel != null)
            {
                if (missionUserStep >= 0 && tel.LastCanceledStepIndex > missionUserStep)
                    return true;
                if (missionUserStep >= 0 && tel.LatestUserStepIndex > missionUserStep && prevSt != "waiting_user")
                {
                    if (prevSt == "paused_unfinished" && idleGapMs <= StalePausedResetMs && ExplicitTargetParser.IsContinuationReply(newUserInput))
                        return false;
                    return true;
                }
            }

            // 4. Stale idle gap (>10 minutes without backgroundActive): NEVER carry over unfinished steps across hours!
            if (!bgActive && idleGapMs > StalePausedResetMs)
            {
                return true;
            }

            // 5. Paused unfinished steps within 10 minutes: continue ONLY on brief continuation reply; reset on brand-new task request!
            if (prevSt == "paused_unfinished")
            {
                string prevIn = GetStr(state, "lastUserInput", "").Trim();
                if (!string.IsNullOrEmpty(newUserInput) && newUserInput != prevIn && !ExplicitTargetParser.IsContinuationReply(newUserInput))
                    return true;
                return false;
            }

            // 6. Waiting for user answer to ask_question within 10 minutes: continue mission!
            if (prevSt == "waiting_user")
            {
                return false;
            }

            // 7. Synthetic harness or missing Stop hook where status is still "running" and invNum==0 explicitly arrived with a different user prompt
            if (hasExplicitInvNum && !string.IsNullOrEmpty(newUserInput) && newUserInput != GetStr(state, "lastUserInput", "").Trim())
            {
                return true;
            }

            return false;
        }

        private static Dictionary<string, object> CreateInitialState(
            string convId,
            string rootConvId,
            string modelName,
            long nowMs,
            string lastUserInput,
            TranscriptTelemetry tel)
        {
            var st = new Dictionary<string, object>
            {
                { "conversationId", convId },
                { "rootConversationId", rootConvId ?? "" },
                { "missionGeneration", 1L },
                { "missionId", convId + "#g1" },
                { "modelName", modelName },
                { "startedAtMs", nowMs },
                { "cumulativeSessionSteps", 0L }
            };
            PopulateCleanMissionFields(st, 1L, nowMs, lastUserInput, tel);
            return st;
        }

        private static void ResetStateForNewMission(
            Dictionary<string, object> state,
            long nowMs,
            string newUserInput,
            TranscriptTelemetry tel)
        {
            long prevCumSteps = GetLong(state, "cumulativeSessionSteps", 0L)
                              + GetLong(state, "invocationCount", 0L)
                              + GetLong(state, "toolCallCount", 0L);
            state["cumulativeSessionSteps"] = prevCumSteps;

            long nextGen = GetLong(state, "missionGeneration", 1L) + 1L;
            string convId = GetStr(state, "conversationId", "default");
            state["missionGeneration"] = nextGen;
            state["missionId"] = convId + "#g" + nextGen;

            PopulateCleanMissionFields(state, nextGen, nowMs, newUserInput, tel);
        }

        private static void PopulateCleanMissionFields(
            Dictionary<string, object> state,
            long generation,
            long nowMs,
            string userInput,
            TranscriptTelemetry tel)
        {
            bool hasAtt = tel != null && tel.LatestUserHasAttachment;
            bool hasHeavy = tel != null && tel.LatestUserHasHeavyMedia;
            bool pAtt, pHeavy;
            TranscriptTailReader.DetectCitedAttachmentsInSingleTurn(userInput, false, out pAtt, out pHeavy);
            hasAtt = hasAtt || pAtt;
            hasHeavy = hasHeavy || pHeavy;

            int sustainedSec, mediaSec;
            ExplicitTargetParser.ParsePromptDurations(userInput, out sustainedSec, out mediaSec);
            string intent = SurvivalEtaEngine.ClassifyPromptIntentAtT0(userInput, hasAtt, hasHeavy);

            state["missionStartedAtMs"] = nowMs;
            state["turnStartedAtMs"] = nowMs;
            state["updatedAtMs"] = nowMs;
            state["lastHookAtMs"] = nowMs;
            state["missionStartUserStepIndex"] = tel != null ? (long)tel.LatestUserStepIndex : -1L;
            state["latestUserStepIndex"] = tel != null ? (long)tel.LatestUserStepIndex : -1L;
            state["wallClockMs"] = 0L;
            state["activeElapsedMs"] = 0L;
            state["agentActiveMs"] = 0L;
            state["backgroundElapsedMs"] = 0L;
            state["userWaitElapsedMs"] = 0L;
            state["llmTotalMs"] = 0L;
            state["llmPhasePlanMs"] = 0L;
            state["llmPhaseGenMs"] = 0L;
            state["llmPhaseWrapMs"] = 0L;
            state["toolTotalMs"] = 0L;
            state["invocationCount"] = 0L;
            state["completedResponsesCount"] = 0L;
            state["toolCallCount"] = 0L;
            state["workToolCount"] = 0L;
            state["firstWorkToolDoneSec"] = -1L;
            state["editsCount"] = 0L;
            state["cmdsAfterEditCount"] = 0L;
            state["heavyCallsCount"] = 0L;
            state["searchProbeCount"] = 0L;
            state["errorCount"] = 0L;
            state["consecutiveErrors"] = 0L;
            state["backgroundActive"] = false;
            state["launchedBackgroundJob"] = false;
            state["status"] = "running";
            state["currentActivity"] = "初始化任务";
            state["focusTitle"] = "";
            state["detectedSkillWorkflow"] = "";
            state["promptIntent"] = intent;
            state["hasCitedAttachment"] = hasAtt;
            state["hasHeavyMedia"] = hasHeavy;
            state["mentionedMediaDurationSec"] = (long)mediaSec;
            state["explicitTargetSec"] = (long)sustainedSec;
            state["promptExplicitTargetSec"] = (long)sustainedSec;
            state["explicitTargetIsUpperBound"] = false;
            state["explicitTargetSource"] = sustainedSec > 0 ? "user_prompt" : "";
            state["initialTotalPointSec"] = 0L;
            state["initialTotalMinSec"] = 0L;
            state["initialTotalMaxSec"] = 0L;
            state["baselineSource"] = "";
            state["peakTimeRatioPercent"] = 0L;
            state["frozenProgressPercent"] = 0L;
            state["p2TagBaseTurns"] = -1L;
            state["p2TagUncertain"] = false;
            state["p2TagHeavy"] = false;
            state["p2TagCompletedResponsesAtEmit"] = 0L;
            state["lastUserInput"] = userInput ?? "";
            state["steps"] = new ArrayList();
            state["autoStages"] = new ArrayList();
            state["recentTools"] = new ArrayList();
            state["inFlightTools"] = new Dictionary<string, object>();
            state["activeChildSubagents"] = new Dictionary<string, object>();
            state["pluginBreakdownMs"] = new Dictionary<string, object>();
            state["externalProgress"] = new Dictionary<string, object>();
            state["factEvents"] = new ArrayList();
            state["frozenCheckpoints"] = new Dictionary<string, object>();
            state["lastRenderedMilestoneKey"] = "";
        }

        // P0 Fix: NEVER infer mission target or background job from NotificationTimeoutSeconds!
        // Bound launchOffsetSec strictly to current mission's activeElapsedMs / 1000!
        private static void InspectToolForExplicitTarget(
            Dictionary<string, object> state,
            string toolName,
            Dictionary<string, object> toolArgs,
            long curActiveElapsedMs,
            out int recordedTargetSec,
            out bool isUpperBound)
        {
            recordedTargetSec = 0;
            isUpperBound = false;
            if (toolArgs == null) return;

            int curTarget = (int)GetLong(state, "explicitTargetSec", 0L);
            int launchOffsetSec = (int)Math.Max(0L, Math.Min(86400L, curActiveElapsedMs / 1000L));

            if (toolName == "run_command")
            {
                string cmd = GetStr(toolArgs, "CommandLine", "");
                int cmdTarget = 0;

                Match mMin = Regex.Match(cmd, @"-DurationMinutes\s+(\d+)", RegexOptions.IgnoreCase);
                if (mMin.Success)
                {
                    int mins = Convert.ToInt32(mMin.Groups[1].Value);
                    if (mins > 0 && mins <= 1440) cmdTarget = Math.Max(cmdTarget, mins * 60);
                }
                Match mSec = Regex.Match(cmd, @"-DurationSeconds\s+(\d+)", RegexOptions.IgnoreCase);
                if (mSec.Success)
                {
                    int secs = Convert.ToInt32(mSec.Groups[1].Value);
                    if (secs >= 120 && secs <= 86400) cmdTarget = Math.Max(cmdTarget, secs);
                }

                // IsDaemon launches a background server/watcher (detached support daemon, NOT a target duration)
                if (cmdTarget > 0)
                {
                    state["launchedBackgroundJob"] = true;
                    int totalMissionTarget = launchOffsetSec + cmdTarget;
                    if (totalMissionTarget > curTarget)
                    {
                        state["explicitTargetSec"] = (long)totalMissionTarget;
                        state["explicitTargetIsUpperBound"] = false;
                        state["explicitTargetSource"] = "command_duration_flag";
                        recordedTargetSec = totalMissionTarget;
                    }
                }
            }
            else if (toolName == "schedule")
            {
                bool isDaemonCron = GetBool(toolArgs, "IsDaemon", false);
                if (!isDaemonCron) state["launchedBackgroundJob"] = true;

                long durSec = GetLong(toolArgs, "DurationSeconds", 0L);
                string timerCond = GetStr(toolArgs, "TimerCondition", "never").ToLowerInvariant();
                bool canFinishEarly = !string.IsNullOrEmpty(timerCond) && timerCond != "never";
                int schedTarget = (durSec >= 120 && durSec <= 86400) ? (int)durSec : 0;

                string cron = GetStr(toolArgs, "CronExpression", "").Trim();
                long maxIter = GetLong(toolArgs, "MaxIterations", 0L);
                if (!isDaemonCron && !string.IsNullOrEmpty(cron) && maxIter > 0)
                {
                    canFinishEarly = true;
                    Match mCron = Regex.Match(cron, @"^\*/(\d+)\s+");
                    if (mCron.Success)
                    {
                        int everyMin = Convert.ToInt32(mCron.Groups[1].Value);
                        int totalCronSec = everyMin * 60 * (int)maxIter;
                        if (totalCronSec >= 120 && totalCronSec <= 86400)
                            schedTarget = Math.Max(schedTarget, totalCronSec);
                    }
                }

                if (schedTarget > 0)
                {
                    int totalMissionTarget = launchOffsetSec + schedTarget;
                    if (totalMissionTarget > curTarget)
                    {
                        state["explicitTargetSec"] = (long)totalMissionTarget;
                        state["explicitTargetIsUpperBound"] = canFinishEarly;
                        state["explicitTargetSource"] = "schedule";
                        recordedTargetSec = totalMissionTarget;
                        isUpperBound = canFinishEarly;
                    }
                }
            }
        }

        private static void TrackParallelSubagentStart(
            Dictionary<string, object> state,
            string toolName,
            string toolId,
            Dictionary<string, object> toolArgs,
            long nowMs)
        {
            if (toolName != "invoke_subagent" || toolArgs == null) return;
            string subType = GetStr(toolArgs, "TypeName", "").ToLowerInvariant();
            string role = GetStr(toolArgs, "Role", "Subagent");
            // Exclude browser or standing monitor daemons from blocking critical-path wait unless actively invoked
            bool isDetachedService = subType == "browser" || role.ToLowerInvariant().Contains("monitor") || role.ToLowerInvariant().Contains("daemon");
            if (isDetachedService) return;

            var map = GetDict(state, "activeChildSubagents") ?? new Dictionary<string, object>();
            map[toolId] = new Dictionary<string, object>
            {
                { "toolCallId", toolId },
                { "typeName", subType },
                { "role", role },
                { "startedAtMs", nowMs },
                { "childConversationId", "" }
            };
            state["activeChildSubagents"] = map;
        }

        private static void TrackParallelSubagentFinish(
            Dictionary<string, object> state,
            string toolName,
            string toolId,
            Dictionary<string, object> payload)
        {
            if (toolName != "invoke_subagent") return;
            var map = GetDict(state, "activeChildSubagents");
            if (map == null || !map.ContainsKey(toolId)) return;

            // Extract spawned child conversationId from toolResult/output if available; otherwise mark invoke launched
            string childCid = "";
            var resDict = GetDict(payload, "toolResult") ?? GetDict(payload, "result");
            if (resDict != null) childCid = SanitizeId(GetStr(resDict, "conversationId", ""));
            if (!string.IsNullOrEmpty(childCid) && childCid != "default")
            {
                var entry = map[toolId] as Dictionary<string, object>;
                if (entry != null) entry["childConversationId"] = childCid;
            }
            else
            {
                map.Remove(toolId);
            }
        }

        private static bool HasActiveBlockingChildSubagent(Dictionary<string, object> state)
        {
            var map = GetDict(state, "activeChildSubagents");
            return map != null && map.Count > 0;
        }

        private static void IngestUpdateFocus(Dictionary<string, object> state, Dictionary<string, object> toolArgs)
        {
            string rawFocus = GetStr(toolArgs, "focus", "").Trim();
            if (string.IsNullOrEmpty(rawFocus)) return;

            string cleanFocus;
            int remTurns;
            bool isUnc, isHeavy;
            bool hasValidTag = ExplicitTargetParser.TryParseP2FocusMicroTag(rawFocus, out cleanFocus, out remTurns, out isUnc, out isHeavy);

            state["focusTitle"] = hasValidTag ? cleanFocus : rawFocus;
            if (string.IsNullOrEmpty(GetStr(state, "lastUserInput", "")))
            {
                state["lastUserInput"] = GetStr(state, "focusTitle", "");
            }

            if (hasValidTag && Environment.GetEnvironmentVariable("TASK_ETA_P2_TAG_EXPERIMENT") == "1")
            {
                state["p2TagBaseTurns"] = (long)remTurns;
                state["p2TagUncertain"] = isUnc;
                state["p2TagHeavy"] = isHeavy;
                state["p2TagCompletedResponsesAtEmit"] = GetLong(state, "completedResponsesCount", 0L);
            }
        }

        private static void RefreshStatePredictionAndCheckpoints(
            Dictionary<string, object> state,
            List<Dictionary<string, object>> corpus,
            long curActiveMs,
            bool isCompleted,
            long nowMs)
        {
            SurvivalEtaEngine.EnsureFrozenCheckpoints(state, corpus, curActiveMs, isCompleted, nowMs);

            var snap = SurvivalEtaEngine.BuildLiveCausalSnapshot(state, curActiveMs, nowMs);
            var pred = SurvivalEtaEngine.EvaluateCausalPrediction(snap, corpus, null);

            int curPct = SurvivalEtaEngine.GetInt(pred, "progressPercent", 1);
            if (!isCompleted && curPct > (int)GetLong(state, "peakTimeRatioPercent", 0L))
            {
                state["peakTimeRatioPercent"] = (long)curPct;
            }

            int totPt = SurvivalEtaEngine.GetInt(pred, "totalPointSec", 30);
            if (GetLong(state, "initialTotalPointSec", 0L) <= 0L)
            {
                state["initialTotalPointSec"] = (long)totPt;
                state["initialTotalMinSec"] = (long)SurvivalEtaEngine.GetInt(pred, "totalMinSec", 20);
                state["initialTotalMaxSec"] = (long)SurvivalEtaEngine.GetInt(pred, "totalMaxSec", 45);
                state["baselineSource"] = GetStr(state, "promptIntent", "survival_t0");
            }

            pred["initialTotalPointSec"] = (int)GetLong(state, "initialTotalPointSec", totPt);
            pred["initialTotalMinSec"] = (int)GetLong(state, "initialTotalMinSec", totPt);
            pred["initialTotalMaxSec"] = (int)GetLong(state, "initialTotalMaxSec", totPt);
            pred["baselineSource"] = GetStr(state, "baselineSource", "survival_t0");
            pred["explicitTargetSec"] = (int)GetLong(state, "explicitTargetSec", 0L);

            if (SurvivalEtaEngine.HasExplicitSteps(state))
            {
                var steps = state["steps"] as ArrayList;
                int doneCnt = SurvivalEtaEngine.GetInt(snap, "doneSteps", 0);
                int totCnt = SurvivalEtaEngine.GetInt(snap, "totalSteps", steps != null ? steps.Count : 0);
                string activeTitle = "";
                if (steps != null)
                {
                    for (int i = 0; i < steps.Count; i++)
                    {
                        var s = steps[i] as Dictionary<string, object>;
                        if (s != null && GetStr(s, "status", "") == "in_progress")
                        {
                            activeTitle = GetStr(s, "title", "");
                            break;
                        }
                    }
                }
                pred["doneSteps"] = doneCnt;
                pred["totalSteps"] = totCnt;
                pred["stepProgressPercent"] = totCnt > 0 ? (int)Math.Round((doneCnt * 100.0) / totCnt) : 0;
                pred["phaseLabel"] = isCompleted
                    ? "整场任务已完成"
                    : (!string.IsNullOrEmpty(activeTitle) ? string.Format("步骤 {0}/{1} · {2}", Math.Min(totCnt, doneCnt + 1), totCnt, activeTitle) : string.Format("步骤已完成 {0}/{1}", doneCnt, totCnt));
                pred["localStageSummary"] = GetStr(state, "currentActivity", "执行中");
            }
            else
            {
                var autoStages = SurvivalEtaEngine.BuildCausalAutoStages(state, totPt);
                state["autoStages"] = autoStages;
                pred["phaseLabel"] = isCompleted ? "整场任务已完成" : InferPhaseLabel(state);
                pred["localStageSummary"] = isCompleted ? "全部阶段已执行完毕" : ("当前动作: " + GetStr(state, "currentActivity", "执行中"));
            }

            state["eta"] = pred;
        }

        private static string InferPhaseLabel(Dictionary<string, object> state)
        {
            string st = GetStr(state, "status", "running");
            if (st == "waiting_user") return "等待人工确认 (计时已冻结)";
            if (st == "canceled") return "已手动停止";
            if (st == "stopped_error") return "异常终止";
            if (st == "paused_unfinished") return "阶段已暂停";
            if (st == "retrying") return "报错修复重试期";
            if (GetLong(state, "editsCount", 0L) > 0L)
                return GetLong(state, "cmdsAfterEditCount", 0L) > 0L ? "验证通过与交付收尾期" : "代码编写与修改期";
            if (GetLong(state, "workToolCount", 0L) > 0L)
                return "上下文探测与分析期";
            return "规划与推理期";
        }

        private static void AppendFactEvent(
            Dictionary<string, object> state,
            long activeElapsedMs,
            long wallMs,
            string evtName,
            string toolName,
            string toolId,
            bool ok,
            long durMs,
            Dictionary<string, object> extra)
        {
            var list = state.ContainsKey("factEvents") ? state["factEvents"] as ArrayList : null;
            if (list == null)
            {
                list = new ArrayList();
                state["factEvents"] = list;
            }
            // Cap at 400 compact events per mission so state JSON stays <48 KB even on huge runs
            if (list.Count >= 400) return;

            var ev = new Dictionary<string, object>
            {
                { "tMs", activeElapsedMs },
                { "wallMs", wallMs },
                { "evt", evtName }
            };
            if (!string.IsNullOrEmpty(toolName)) ev["tool"] = toolName;
            if (!string.IsNullOrEmpty(toolId)) ev["toolId"] = toolId;
            if (!ok) ev["ok"] = false;
            if (durMs > 0L) ev["durMs"] = durMs;
            if (extra != null)
            {
                foreach (var kv in extra) ev[kv.Key] = kv.Value;
            }
            list.Add(ev);
        }

        // Default 100% ZERO agent intrusion: returns "{}" unless TASK_ETA_INLINE_INJECT=1 is explicitly opted in!
        private static string BuildOptionalMilestoneMarkdown(Dictionary<string, object> state, int invNum, JavaScriptSerializer serializer)
        {
            if (Environment.GetEnvironmentVariable("TASK_ETA_INLINE_INJECT") != "1")
                return "{}";

            var eta = GetDict(state, "eta");
            if (eta == null || invNum <= 0) return "{}";
            int elapS = SurvivalEtaEngine.GetInt(eta, "elapsedSec", 0);
            if (elapS < 45) return "{}";

            string mKey = "time:" + (elapS / 45);
            if (mKey == GetStr(state, "lastRenderedMilestoneKey", "")) return "{}";
            state["lastRenderedMilestoneKey"] = mKey;

            string md = string.Format(
                "⏳ **任务进度** `{0}` **{1}%** ｜ 已用 **{2}s** · 预计剩余 **~{3}s** ({4}s–{5}s)",
                GetStr(eta, "progressBar", ""),
                SurvivalEtaEngine.GetInt(eta, "progressPercent", 0),
                elapS,
                SurvivalEtaEngine.GetInt(eta, "etaPointSec", 0),
                SurvivalEtaEngine.GetInt(eta, "etaMinSec", 0),
                SurvivalEtaEngine.GetInt(eta, "etaMaxSec", 0));

            return serializer.Serialize(new Dictionary<string, object>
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
                                    { "metadata", new Dictionary<string, object> { { "user_markdown", md } } }
                                }
                            }
                        }
                    }
                }
            });
        }

        private static Dictionary<string, object> BuildLegacyAccuracyEntry(Dictionary<string, object> state, long actualTotalSec, long nowMs)
        {
            if (actualTotalSec < 2L) return null;
            long initMin = GetLong(state, "initialTotalMinSec", actualTotalSec);
            long initMax = GetLong(state, "initialTotalMaxSec", actualTotalSec);
            long initPt = GetLong(state, "initialTotalPointSec", (initMin + initMax) / 2L);
            bool inRange = actualTotalSec >= initMin && actualTotalSec <= initMax;
            double ratioAcc = Math.Round((Math.Min((double)initPt, (double)actualTotalSec) / Math.Max(1.0, Math.Max((double)initPt, (double)actualTotalSec))) * 100.0, 1);

            string title = ExplicitTargetParser.ExtractUserRequestOnly(GetStr(state, "lastUserInput", "")).Replace("\r", " ").Replace("\n", " ").Trim();
            if (title.Length > 28) title = title.Substring(0, 28) + "…";

            return new Dictionary<string, object>
            {
                { "timestampMs", nowMs },
                { "engineVersion", AtomicFileStore.EngineVersion },
                { "conversationId", GetStr(state, "conversationId", "") },
                { "missionId", GetStr(state, "missionId", "") },
                { "taskTitle", title },
                { "modelName", GetStr(state, "modelName", "") },
                { "baselineSource", GetStr(state, "baselineSource", "") },
                { "actualTotalSec", actualTotalSec },
                { "userWaitSec", GetLong(state, "userWaitElapsedMs", 0L) / 1000L },
                { "wallClockSec", GetLong(state, "wallClockMs", 0L) / 1000L },
                { "initialTotalMinSec", initMin },
                { "initialTotalMaxSec", initMax },
                { "initialMidSec", (double)initPt },
                { "withinBaselineRange", inRange },
                { "accuracyPct", ratioAcc },
                { "llmSec", Math.Round(GetLong(state, "llmTotalMs", 0L) / 1000.0, 1) },
                { "toolSec", Math.Round(GetLong(state, "toolTotalMs", 0L) / 1000.0, 1) }
            };
        }

        private static Dictionary<string, object> BuildImmutableMissionEvalEntry(Dictionary<string, object> state, long actualActiveSec, long nowMs)
        {
            if (actualActiveSec < 2L) return null;
            return new Dictionary<string, object>
            {
                { "timestampMs", nowMs },
                { "engineVersion", AtomicFileStore.EngineVersion },
                { "conversationId", GetStr(state, "conversationId", "") },
                { "missionId", GetStr(state, "missionId", "") },
                { "missionGeneration", GetLong(state, "missionGeneration", 1L) },
                { "modelName", GetStr(state, "modelName", "") },
                { "promptIntent", GetStr(state, "promptIntent", "") },
                { "hasCitedAttachment", GetBool(state, "hasCitedAttachment", false) },
                { "hasHeavyMedia", GetBool(state, "hasHeavyMedia", false) },
                { "actualActiveSec", actualActiveSec },
                { "agentActiveSec", GetLong(state, "agentActiveMs", 0L) / 1000L },
                { "backgroundSec", GetLong(state, "backgroundElapsedMs", 0L) / 1000L },
                { "userWaitSec", GetLong(state, "userWaitElapsedMs", 0L) / 1000L },
                { "wallClockSec", GetLong(state, "wallClockMs", 0L) / 1000L },
                { "invocationCount", GetLong(state, "invocationCount", 0L) },
                { "workToolCount", GetLong(state, "workToolCount", 0L) },
                { "errorCount", GetLong(state, "errorCount", 0L) },
                { "frozenCheckpoints", state.ContainsKey("frozenCheckpoints") ? state["frozenCheckpoints"] : new Dictionary<string, object>() }
            };
        }

        private static void IngestUpdateSteps(
            Dictionary<string, object> state,
            Dictionary<string, object> toolArgs,
            List<KeyValuePair<string, double>> ewmaUpdates,
            long nowMs,
            out int doneCountOut,
            out int totalCountOut)
        {
            doneCountOut = 0;
            totalCountOut = 0;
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
                    if (d != null && !GetBool(d, "isAutoStage", false))
                    {
                        string t = GetStr(d, "title", "");
                        if (!string.IsNullOrEmpty(t) && !prevMap.ContainsKey(t)) prevMap[t] = d;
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
                totalCountOut++;
                if (status == "done" || status == "skipped") doneCountOut++;

                long startedAt = 0L, durationMs = 0L, llmMs = 0L, coreToolMs = 0L, cmdMs = 0L, pluginMs = 0L, errCnt = 0L, toolCalls = 0L;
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
                else if ((status == "done" || status == "skipped") && durationMs == 0L)
                {
                    long sumTracked = llmMs + coreToolMs + cmdMs + pluginMs;
                    long turnStart = GetLong(state, "turnStartedAtMs", nowMs);
                    long sameTurnWall = (startedAt >= turnStart && startedAt > 0L) ? Math.Max(0L, nowMs - startedAt) : 0L;
                    durationMs = Math.Max(sumTracked, sameTurnWall);
                    subPhase = "已完成";
                    if (status == "done" && durationMs >= 1500L && durationMs <= 600000L)
                    {
                        ewmaUpdates.Add(new KeyValuePair<string, double>("cat:" + category, durationMs / 1000.0));
                    }
                }

                normalized.Add(new Dictionary<string, object>
                {
                    { "title", title },
                    { "status", status },
                    { "category", category },
                    { "categoryLabel", TranslateCategory(category) },
                    { "startedAtMs", startedAt },
                    { "durationMs", durationMs },
                    { "expectedSec", (int)GetRawCategoryFallback(category) },
                    { "llmMs", llmMs },
                    { "coreToolMs", coreToolMs },
                    { "cmdMs", cmdMs },
                    { "pluginMs", pluginMs },
                    { "errorCount", errCnt },
                    { "toolCalls", toolCalls },
                    { "currentSubPhase", subPhase },
                    { "isAutoStage", false }
                });
            }
            state["steps"] = normalized;
        }

        private static string InspectToolForSkillWorkflow(Dictionary<string, object> state, string toolName, Dictionary<string, object> toolArgs)
        {
            if (toolName == "read_file" && toolArgs != null)
            {
                string p = GetStr(toolArgs, "Path", "").ToLowerInvariant().Replace('\\', '/');
                if (p.Contains("skill.md") || p.Contains("/skills/"))
                {
                    if (TranscriptTailReader.ContainsAny(p, "generative_ui", "mcp-app-development", "/theme/", "canva", "figma"))
                    {
                        state["detectedSkillWorkflow"] = "generative_visual";
                        return "generative_visual";
                    }
                    if (TranscriptTailReader.ContainsAny(p, "cad-", "gemcad-", "easyeda", "robotics"))
                    {
                        state["detectedSkillWorkflow"] = "cad_cae";
                        return "cad_cae";
                    }
                }
            }
            return "";
        }

        private static bool HasUnfinishedSteps(Dictionary<string, object> state)
        {
            if (!SurvivalEtaEngine.HasExplicitSteps(state)) return false;
            var steps = state["steps"] as ArrayList;
            if (steps == null) return false;
            foreach (object item in steps)
            {
                var s = item as Dictionary<string, object>;
                if (s == null || GetBool(s, "isAutoStage", false)) continue;
                string st = GetStr(s, "status", "pending");
                if (st != "done" && st != "skipped") return true;
            }
            return false;
        }

        public static string ClassifyStepCategory(string title)
        {
            string lower = (title ?? "").ToLowerInvariant();
            if (TranscriptTailReader.ContainsAny(lower, "部署", "推送", "发布", "打包", "热更新", "deploy", "push", "publish", "release"))
                return "deployment";
            if (TranscriptTailReader.ContainsAny(lower, "pdf", "坐标", "印章", "考核表", "表单", "矢量")
                && TranscriptTailReader.ContainsAny(lower, "解析", "坐标", "填写", "合成", "矢量", "渲染", "逐页", "视觉", "校验"))
                return "coding";
            if (TranscriptTailReader.ContainsAny(lower, "语法", "教案", "试卷", "题库", "练习", "专题", "文档", "文章", "排版", "简历", "翻译", "总结", "汇报", "图表", "可视化", "结论", "报告", "pdf", "docx", "ppt", "markdown", "readme", "chart", "report"))
                return "content";
            if ((lower.Contains("脚本") || lower.Contains("script")) && TranscriptTailReader.ContainsAny(lower, "构建", "编写", "创建", "实现"))
                return "coding";
            if (TranscriptTailReader.ContainsAny(lower, "调研", "探索", "分析", "审计", "排查", "定位", "诊断", "读取", "检索", "采集", "扫描", "research", "inspect", "audit", "explore", "analyze", "search", "read"))
                return "research";
            if (TranscriptTailReader.ContainsAny(lower, "测试", "压测", "实测", "校准", "基准", "回归", "断言", "对比", "构建", "编译", "验证", "仿真", "求解", "检查", "巡检", "回测", "test", "stress", "benchmark", "build", "compile", "verify"))
                return "verification";
            if (TranscriptTailReader.ContainsAny(lower, "编写", "实现", "修改", "修复", "重构", "升级", "调优", "迭代", "创建", "设计", "开发", "初始化", "implement", "write", "edit", "fix", "refactor", "upgrade", "create"))
                return "coding";
            return "default";
        }

        public static double GetRawCategoryFallback(string category)
        {
            if (category == "content") return 22.0;
            if (category == "research") return 22.0;
            if (category == "coding") return 42.0;
            if (category == "verification") return 48.0;
            if (category == "deployment") return 25.0;
            return 32.0;
        }

        private static string TranslateCategory(string cat)
        {
            if (cat == "content") return "文档生成";
            if (cat == "research") return "调研探索";
            if (cat == "coding") return "编码实现";
            if (cat == "verification") return "构建测试";
            if (cat == "deployment") return "部署发布";
            return "通用执行";
        }

        private static string ClassifyPluginOrToolBucket(string toolName)
        {
            if (string.IsNullOrEmpty(toolName)) return "Core Tools";
            if (toolName == "run_command") return "Shell & Commands";
            if (toolName == "invoke_subagent" || toolName == "run_workflow" || toolName == "schedule") return "Subagents & Schedules";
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
            if (toolName.StartsWith("mcp_")) return "调用插件工具: " + toolName.Substring(4);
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

        private static void RecordPhaseLlmMs(Dictionary<string, object> state, long durMs)
        {
            if (durMs <= 0L) return;
            long workCalls = GetLong(state, "workToolCount", 0L);
            long edits = GetLong(state, "editsCount", 0L);
            if (workCalls == 0L) state["llmPhasePlanMs"] = GetLong(state, "llmPhasePlanMs", 0L) + durMs;
            else if (edits == 0L) state["llmPhaseGenMs"] = GetLong(state, "llmPhaseGenMs", 0L) + durMs;
            else state["llmPhaseWrapMs"] = GetLong(state, "llmPhaseWrapMs", 0L) + durMs;
        }

        private static void MarkActiveStepStopped(Dictionary<string, object> state, string label)
        {
            var steps = state.ContainsKey("steps") ? state["steps"] as ArrayList : null;
            if (steps == null) return;
            foreach (object item in steps)
            {
                var s = item as Dictionary<string, object>;
                if (s != null && GetStr(s, "status", "") == "in_progress")
                    s["currentSubPhase"] = label;
            }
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

        private static void AddBucketMs(Dictionary<string, object> state, string bucket, long durMs)
        {
            if (durMs <= 0L) return;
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
            if (SurvivalEtaEngine.IsMetaTool(toolName)) return;
            var arr = state.ContainsKey("recentTools") ? state["recentTools"] as ArrayList : null;
            if (arr == null) arr = new ArrayList();
            arr.Add(toolName);
            while (arr.Count > 8) arr.RemoveAt(0);
            state["recentTools"] = arr;
        }

        private static void UpdateEwma(Dictionary<string, object> ewma, string key, double sampleSec)
        {
            if (sampleSec <= 0.05 || sampleSec > 3600.0) return;
            double alpha = 0.30;
            if (ewma.ContainsKey(key))
            {
                double prev = Convert.ToDouble(ewma[key], CultureInfo.InvariantCulture);
                ewma[key] = Math.Round(alpha * sampleSec + (1.0 - alpha) * prev, 3);
            }
            else
            {
                ewma[key] = Math.Round(sampleSec, 3);
            }
        }

        private static string ResolveDataDir(string artifactDir)
        {
            string pluginData = Environment.GetEnvironmentVariable("PLUGIN_DATA");
            if (!string.IsNullOrWhiteSpace(pluginData) && !pluginData.Contains("${")) return pluginData;
            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string agyPluginData = Path.Combine(userProfile, ".gemini", "antigravity", "plugin_data", "task-eta");
            if (Directory.Exists(agyPluginData)) return agyPluginData;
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

        private static long ClampDuration(long durMs, long capMs)
        {
            if (durMs < 0L) return 0L;
            return durMs > capMs ? capMs : durMs;
        }

        private static string GetStr(Dictionary<string, object> d, string key, string def)
        {
            if (d != null && d.ContainsKey(key) && d[key] != null) return Convert.ToString(d[key]);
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

        private static bool GetBool(Dictionary<string, object> d, string key, bool def)
        {
            if (d != null && d.ContainsKey(key) && d[key] != null)
            {
                try { return Convert.ToBoolean(d[key]); } catch { }
            }
            return def;
        }

        private static Dictionary<string, object> GetDict(Dictionary<string, object> d, string key)
        {
            if (d != null && d.ContainsKey(key)) return d[key] as Dictionary<string, object>;
            return null;
        }
    }
}
