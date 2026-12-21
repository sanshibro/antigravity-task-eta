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
    public static class Collector
    {
        private const long IdleGapCapMs = 120000;          // Exclude >120s human idle gaps when fully idle
        private const long BackgroundGapCapMs = 14400000;  // Allow up to 4h wall-clock accumulation while background tasks run

        public static int Main(string[] args)
        {
            Console.OutputEncoding = new UTF8Encoding(false);

            if (args != null && args.Length > 0 && args[0] == "--train-history")
            {
                return RunCliTrainHistory(args);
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
                if (evt == "PreToolUse")
                    WriteUtf8Line("{\"decision\":\"allow\"}");
                else if (evt == "Stop")
                    WriteUtf8Line("{\"decision\":\"stop\"}");
                else
                    WriteUtf8Line("{}");
            }
            return 0;
        }

        private static int RunCliTrainHistory(string[] args)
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
            var report = SupervisedEtaEngine.TrainAndEvaluateFromHistory(
                brainDir,
                dataDir,
                outReport,
                ClassifyStepCategory,
                GetRawCategoryFallback,
                serializer);
            WriteUtf8Line(serializer.Serialize(report));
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
            string lastUserInput = GetStr(payload, "lastUserInput", "").Trim();

            string dataDir = ResolveDataDir(artifactDir);
            string stateDir = Path.Combine(dataDir, "state");
            string historyDir = Path.Combine(dataDir, "history");
            string extDir = Path.Combine(dataDir, "external_progress");
            Directory.CreateDirectory(stateDir);
            Directory.CreateDirectory(historyDir);
            Directory.CreateDirectory(extDir);

            string statePath = Path.Combine(stateDir, convId + ".json");
            string ewmaPath = Path.Combine(historyDir, "ewma.json");
            string mlPath = Path.Combine(historyDir, "ml_model.json");
            string activePointerPath = Path.Combine(stateDir, "_latest.json");

            var ewma = LoadJsonDict(ewmaPath, serializer);
            var mlModel = SupervisedEtaEngine.LoadOrCreateModel(mlPath, serializer);
            var state = LoadJsonDict(statePath, serializer);

            if (state.Count == 0 || hookEvent == "SessionStart")
            {
                state = CreateInitialState(convId, modelName, nowMs, lastUserInput);
            }

            state["modelName"] = modelName;

            // Evaluate mission continuation vs true new mission reset BEFORE accumulating delta
            int invNum = (int)GetLong(payload, "invocationNum", 0L);
            if (hookEvent == "PreInvocation" && invNum == 0)
            {
                bool shouldReset = ShouldStartNewMission(state, lastUserInput, nowMs);
                if (shouldReset)
                {
                    ResetStateForNewMission(state, nowMs, lastUserInput);
                }
                else
                {
                    // Continuing an active multi-turn / background-woken mission: mark fresh waking turn start
                    state["turnStartedAtMs"] = nowMs;
                    if (GetStr(state, "status", "") == "completed" || GetStr(state, "status", "") == "background_running" || GetStr(state, "status", "") == "paused_unfinished")
                    {
                        state["status"] = "running";
                    }
                    if (!string.IsNullOrEmpty(lastUserInput))
                    {
                        state["lastUserInput"] = lastUserInput;
                    }
                }
            }

            // Detect explicit target duration from user input if present
            if (!string.IsNullOrEmpty(lastUserInput))
            {
                int parsedPromptTarget = ParseExplicitTargetSeconds(lastUserInput);
                if (parsedPromptTarget > 0)
                {
                    int curTarget = (int)GetLong(state, "explicitTargetSec", 0L);
                    if (parsedPromptTarget > curTarget)
                    {
                        state["explicitTargetSec"] = parsedPromptTarget;
                        state["explicitTargetSource"] = "user_prompt";
                    }
                }
            }

            // Accumulate REAL wall-clock elapsed time whenever a turn or background job is actively running.
            // Human idle time ONLY occurs between Stop(fullyIdle=true) and the next PreInvocation(invNum=0),
            // where prevStatus is "completed" or ("paused_unfinished" && !bgActive).
            long prevUpdated = GetLong(state, "updatedAtMs", nowMs);
            long deltaMs = Math.Max(0L, nowMs - prevUpdated);
            string prevStatus = GetStr(state, "status", "idle");
            bool bgActive = GetBool(state, "backgroundActive", false);

            if ((prevStatus == "running" || prevStatus == "retrying") && !(hookEvent == "PreInvocation" && invNum == 0))
            {
                if (deltaMs <= BackgroundGapCapMs)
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
            state["updatedAtMs"] = nowMs;
            state["lastHookAtMs"] = nowMs;

            // Optional external sub-step progress file (only honor if updated within current mission!)
            string extPath = Path.Combine(extDir, convId + ".json");
            if (File.Exists(extPath))
            {
                var extData = LoadJsonDict(extPath, serializer);
                long extUpdated = GetLong(extData, "updatedAtMs", 0L);
                long mStart = GetLong(state, "missionStartedAtMs", 0L);
                if (extData.Count > 0 && extUpdated >= mStart)
                {
                    state["externalProgress"] = extData;
                }
                else
                {
                    try { File.Delete(extPath); } catch { }
                    state["externalProgress"] = new Dictionary<string, object>();
                }
            }

            string outputJson = "{}";

            if (hookEvent == "SessionStart")
            {
                state["status"] = "running";
                RecomputeEta(state, ewma, mlModel, nowMs);
                outputJson = "{}";
            }
            else if (hookEvent == "PreInvocation")
            {
                string curSt = GetStr(state, "status", "running");
                if (curSt != "retrying") state["status"] = "running";
                state["invocationCount"] = GetLong(state, "invocationCount", 0L) + 1L;
                state["currentInvocationStartMs"] = nowMs;
                state["currentActivity"] = "LLM 思考与规划中";

                RecomputeEta(state, ewma, mlModel, nowMs);
                outputJson = BuildOptionalMilestoneMarkdown(state, invNum, serializer);
            }
            else if (hookEvent == "PostInvocation")
            {
                // In Antigravity, PostInvocation runs AFTER tool calls finish.
                // Only record LLM duration here if no PreToolUse already closed currentInvocationStartMs (pure-text response).
                long startMs = GetLong(state, "currentInvocationStartMs", 0L);
                if (startMs > 0L)
                {
                    long durMs = ClampToolOrLlmDuration(nowMs - startMs);
                    state["llmTotalMs"] = GetLong(state, "llmTotalMs", 0L) + durMs;
                    RecordPhaseLlmMs(state, durMs);
                    AddBucketMs(state, "LLM Thinking", durMs);
                    AttributeToActiveStep(state, "llmMs", durMs, "LLM 推理回复", false);
                    UpdateEwma(ewma, "model:" + modelName, durMs / 1000.0);
                    state["currentInvocationStartMs"] = 0L;
                }
                RecomputeEta(state, ewma, mlModel, nowMs);
                outputJson = "{}";
            }
            else if (hookEvent == "PreToolUse")
            {
                string curStTool = GetStr(state, "status", "running");
                if (curStTool != "retrying") state["status"] = "running";
                // Close LLM thinking window at the FIRST PreToolUse of this invocation so tool time is never double-counted into llmTotalMs!
                long invStartMs = GetLong(state, "currentInvocationStartMs", 0L);
                if (invStartMs > 0L)
                {
                    long llmDurMs = ClampToolOrLlmDuration(nowMs - invStartMs);
                    state["llmTotalMs"] = GetLong(state, "llmTotalMs", 0L) + llmDurMs;
                    RecordPhaseLlmMs(state, llmDurMs);
                    AddBucketMs(state, "LLM Thinking", llmDurMs);
                    AttributeToActiveStep(state, "llmMs", llmDurMs, "LLM 推理规划", false);
                    UpdateEwma(ewma, "model:" + modelName, llmDurMs / 1000.0);
                    state["currentInvocationStartMs"] = 0L;
                }

                var toolCall = GetDict(payload, "toolCall");
                string toolId = GetStr(toolCall, "id", "default_tool_id");
                string toolName = GetStr(toolCall, "name", "unknown_tool");
                var toolArgs = GetDict(toolCall, "args");

                state["toolCallCount"] = GetLong(state, "toolCallCount", 0L) + 1L;
                if (!IsZeroCostMetaTool(toolName))
                {
                    state["workToolCount"] = GetLong(state, "workToolCount", 0L) + 1L;
                }
                state["currentToolName"] = toolName;
                state["currentToolStartMs"] = nowMs;

                // Track per-tool-id start timestamps so parallel tool calls never clobber each other!
                var inFlight = GetDict(state, "inFlightTools") ?? new Dictionary<string, object>();
                inFlight[toolId] = nowMs;
                state["inFlightTools"] = inFlight;

                state["currentActivity"] = DescribeToolActivity(toolName, toolArgs);

                InspectToolForExplicitTarget(state, toolName, toolArgs, nowMs);
                InspectToolForSkillWorkflow(state, toolName, toolArgs);

                if (toolName == "update_focus" && toolArgs != null)
                {
                    string focusStr = GetStr(toolArgs, "focus", "").Trim();
                    if (!string.IsNullOrEmpty(focusStr))
                    {
                        state["focusTitle"] = focusStr;
                        if (string.IsNullOrEmpty(GetStr(state, "lastUserInput", "")))
                        {
                            state["lastUserInput"] = focusStr;
                        }
                    }
                }

                if (toolName == "ask_question")
                {
                    // Pause active timer while blocked waiting for human user selection!
                    state["status"] = "waiting_user";
                    state["currentActivity"] = "等待用户确认选项 (计时已暂停)";
                }

                if (toolName == "update_steps")
                {
                    IngestUpdateSteps(state, toolArgs, ewma, nowMs);
                }

                RecomputeEta(state, ewma, mlModel, nowMs);
                outputJson = "{\"decision\":\"allow\"}";
            }
            else if (hookEvent == "PostToolUse")
            {
                var toolCall = GetDict(payload, "toolCall");
                string toolId = GetStr(toolCall, "id", "default_tool_id");
                string toolName = GetStr(toolCall, "name", GetStr(state, "currentToolName", "unknown_tool"));
                var toolArgs = GetDict(toolCall, "args");
                string errStr = GetStr(payload, "error", "");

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

                long durMs = ClampToolOrLlmDuration(nowMs - startMs);
                // Exclude human response think-time during ask_question from agent tool duration!
                if (toolName == "ask_question") durMs = Math.Min(durMs, 1000L);
                bool hasErr = !string.IsNullOrEmpty(errStr);

                // Async standing timers ("schedule") fire PostToolUse when the multi-turn cron expires;
                // never pollute foreground toolTotalMs / File coreToolMs / tool EWMA with multi-hour cron lifetimes!
                if (toolName != "schedule")
                {
                    state["toolTotalMs"] = GetLong(state, "toolTotalMs", 0L) + durMs;

                    string bucket = ClassifyPluginOrToolBucket(toolName);
                    AddBucketMs(state, bucket, durMs);

                    string stepField = "coreToolMs";
                    string subPhase = "文件与上下文工具";
                    if (toolName == "run_command") { stepField = "cmdMs"; subPhase = "终端命令执行"; }
                    else if (toolName.StartsWith("mcp_") || toolName == "invoke_subagent" || toolName == "run_workflow") { stepField = "pluginMs"; subPhase = "插件与子代理协同"; }
                    if (hasErr) subPhase = "报错修复重试";
                    AttributeToActiveStep(state, stepField, durMs, subPhase, hasErr);

                    if (toolName == "edit_file" || toolName == "write_file")
                    {
                        state["editsCount"] = GetLong(state, "editsCount", 0L) + 1L;
                        state["cmdsAfterEditCount"] = 0L;
                    }
                    else if (toolName == "run_command" || toolName.StartsWith("mcp_") || toolName == "invoke_subagent")
                    {
                        state["heavyCallsCount"] = GetLong(state, "heavyCallsCount", 0L) + 1L;
                        if (toolName == "run_command" && !hasErr && GetLong(state, "editsCount", 0L) > 0L)
                        {
                            state["cmdsAfterEditCount"] = GetLong(state, "cmdsAfterEditCount", 0L) + 1L;
                        }
                    }

                    string ewmaKey = BuildToolEwmaKey(toolName, toolArgs);
                    UpdateEwma(ewma, ewmaKey, durMs / 1000.0);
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

                if (toolName == "update_focus" && toolArgs != null)
                {
                    string focusStr = GetStr(toolArgs, "focus", "").Trim();
                    if (!string.IsNullOrEmpty(focusStr))
                    {
                        state["focusTitle"] = focusStr;
                        if (string.IsNullOrEmpty(GetStr(state, "lastUserInput", "")))
                        {
                            state["lastUserInput"] = focusStr;
                        }
                    }
                }

                if (toolName == "ask_question")
                {
                    // Pause active timer while blocked waiting for human user selection!
                    state["status"] = "waiting_user";
                    state["currentActivity"] = "等待用户确认选项 (计时已暂停)";
                }

                if (toolName == "update_steps")
                {
                    IngestUpdateSteps(state, toolArgs, ewma, nowMs);
                }

                UpdateRecentTools(state, toolName);
                if (inFlight == null || inFlight.Count == 0)
                {
                    state["currentToolStartMs"] = 0L;
                }
                RecomputeEta(state, ewma, mlModel, nowMs);
                outputJson = "{}";
            }
            else if (hookEvent == "Stop")
            {
                string reason = GetStr(payload, "terminationReason", "NO_TOOL_CALL");
                bool fullyIdle = GetBool(payload, "fullyIdle", true);
                bool launchedBg = GetBool(state, "launchedBackgroundJob", false);
                bool hasUnfinished = HasUnfinishedSteps(state);

                state["terminationReason"] = reason;
                state["currentInvocationStartMs"] = 0L;
                state["currentToolStartMs"] = 0L;
                state["inFlightTools"] = new Dictionary<string, object>();

                // 1. User Cancel or Error Abort: ALWAYS freeze timer immediately regardless of idle subagents or unfinished steps!
                if (reason == "USER_CANCELED" || reason == "ERROR" || reason.StartsWith("MAX_"))
                {
                    state["backgroundActive"] = false;
                    state["launchedBackgroundJob"] = false;
                    state["status"] = reason == "USER_CANCELED" ? "canceled" : "stopped_error";
                    state["currentActivity"] = reason == "USER_CANCELED" ? "已由用户手动停止" : ("异常终止: " + reason);
                    MarkActiveStepStopped(state, reason == "USER_CANCELED" ? "已手动停止" : "异常中断");
                    RecomputeEta(state, ewma, mlModel, nowMs);
                    outputJson = "{\"decision\":\"stop\"}";
                }
                // 2. Only stay in background_running if THIS mission explicitly launched a long background command/schedule!
                // (An idle browser subagent keeps fullyIdle=false forever and must NOT keep the timer ticking!)
                else if (!fullyIdle && launchedBg)
                {
                    state["backgroundActive"] = true;
                    state["status"] = "background_running";
                    state["currentActivity"] = "后台任务 / 定时巡检持续运行中";
                    RecomputeEta(state, ewma, mlModel, nowMs);
                    outputJson = "{\"decision\":\"stop\"}";
                }
                else if (hasUnfinished)
                {
                    state["backgroundActive"] = false;
                    state["status"] = "paused_unfinished";
                    state["currentActivity"] = "阶段已暂停（等待继续指令）";
                    RecomputeEta(state, ewma, mlModel, nowMs);
                    outputJson = "{\"decision\":\"stop\"}";
                }
                else
                {
                    state["backgroundActive"] = false;
                    state["launchedBackgroundJob"] = false;
                    state["status"] = "completed";
                    state["currentActivity"] = "整场任务已完成";
                    long rawActiveSec = Math.Max(1L, GetLong(state, "activeElapsedMs", 1000L) / 1000L);
                    bool hadExplicitSteps = HasExplicitSteps(state);
                    if (GetLong(state, "explicitTargetSec", 0L) == 0L)
                    {
                        string doneArchetype = DetectEffectiveArchetype(state);
                        // Only update unstructured turn_<archetype> EWMA when the mission did NOT use explicit update_steps
                        // (preventing 15-minute multi-step orchestrations from inflating unstructured code_build from ~180s to 371s!)
                        if (!hadExplicitSteps)
                        {
                            UpdateEwmaAnchored(ewma, "turn_" + doneArchetype + ":" + modelName, (double)rawActiveSec, GetArchetypeDefaultSec(doneArchetype, modelName));
                        }

                        if (rawActiveSec >= 4L && rawActiveSec <= 2400L)
                        {
                            string uPrompt = GetStr(state, "lastUserInput", "");
                            long pDepth = GetLong(state, "cumulativeSessionSteps", 0L);
                            double prevConvMean = GetDouble(state, "convEwmaSec", (double)GetLong(state, "prevMissionElapsedSec", 0L));
                            double anchorSec = GetEwmaValue(ewma, "turn_" + doneArchetype + ":" + modelName, GetArchetypeDefaultSec(doneArchetype, modelName));
                            double[] pX = SupervisedEtaEngine.ExtractPromptFeatures(anchorSec, uPrompt, false, pDepth, prevConvMean, modelName);
                            double[] sX = null;
                            if (hadExplicitSteps)
                            {
                                var stList = state.ContainsKey("steps") ? state["steps"] as ArrayList : null;
                                double mMult = GetModelTierMultiplier(modelName, ewma);
                                double eSum = 0.0;
                                if (stList != null)
                                {
                                    foreach (object o in stList)
                                    {
                                        var sd = o as Dictionary<string, object>;
                                        if (sd != null) eSum += GetCategoryPriorMean(GetStr(sd, "category", "default"), ewma, mMult);
                                    }
                                }
                                sX = SupervisedEtaEngine.ExtractStepsFeatures(stList, eSum, uPrompt, false, pDepth, prevConvMean, modelName);
                            }
                            SupervisedEtaEngine.UpdateOnline(mlModel, pX, sX, hadExplicitSteps, (double)rawActiveSec);
                            SaveJsonAtomically(mlPath, mlModel, serializer);
                        }
                    }
                    RecomputeEta(state, ewma, mlModel, nowMs);
                    var finalEta = GetDict(state, "eta");
                    long finalElapsedSec = finalEta != null ? GetLong(finalEta, "elapsedSec", rawActiveSec) : rawActiveSec;
                    AppendAccuracyLedger(historyDir, state, ewma, finalElapsedSec, nowMs, serializer);
                    outputJson = "{\"decision\":\"stop\"}";
                }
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

        private static bool ShouldStartNewMission(Dictionary<string, object> state, string newUserInput, long nowMs)
        {
            if (GetLong(state, "invocationCount", 0L) == 0L && GetLong(state, "toolCallCount", 0L) == 0L)
            {
                // Brand-new session before any work ran
                return false;
            }

            // If previous run was canceled or errored out, start a clean new mission on the user's next prompt!
            string prevSt = GetStr(state, "status", "");
            if (prevSt == "canceled" || prevSt == "stopped_error")
            {
                return true;
            }

            bool bgActive = GetBool(state, "backgroundActive", false);
            if (bgActive)
            {
                // Background command / subagent / schedule timer is still active -> preserve mission!
                return false;
            }

            if (HasUnfinishedSteps(state))
            {
                // Structured steps still have pending / in_progress items -> preserve mission!
                return false;
            }

            long explicitTarget = GetLong(state, "explicitTargetSec", 0L);
            long activeElapsedSec = GetLong(state, "activeElapsedMs", 0L) / 1000L;
            if (explicitTarget > 0 && activeElapsedSec < (long)(explicitTarget * 0.90))
            {
                // Still inside an explicit target-duration mission window unless previous mission fully completed without background tasks
                string st = GetStr(state, "status", "");
                if (st != "completed") return false;
            }

            string prevInput = GetStr(state, "lastUserInput", "").Trim();
            if (string.IsNullOrEmpty(newUserInput) || newUserInput == prevInput)
            {
                // System / timer / subagent wakeup without a new user message -> preserve mission!
                return false;
            }

            // Previous mission was completed & fully idle, and user sent a brand-new request -> start fresh mission!
            return true;
        }

        private static void ResetStateForNewMission(Dictionary<string, object> state, long nowMs, string newUserInput)
        {
            long prevCumSteps = GetLong(state, "cumulativeSessionSteps", 0L)
                              + GetLong(state, "invocationCount", 0L)
                              + GetLong(state, "toolCallCount", 0L);
            long prevDurSec = Math.Max(0L, GetLong(state, "activeElapsedMs", 0L) / 1000L);
            state["cumulativeSessionSteps"] = prevCumSteps;
            double prevConvEwma = GetDouble(state, "convEwmaSec", 0.0);
            if (prevDurSec >= 4L && prevDurSec <= 2400L)
            {
                // Cap single mega-turn outliers at 260s when updating session momentum so one 18-min build doesn't inflate subsequent 3-min tasks to 9m!
                double cappedForMomentum = Math.Min(260.0, (double)prevDurSec);
                state["prevMissionElapsedSec"] = (long)Math.Round(cappedForMomentum);
                state["convEwmaSec"] = prevConvEwma > 2.0
                    ? Math.Round(0.38 * cappedForMomentum + 0.62 * Math.Min(260.0, prevConvEwma), 2)
                    : cappedForMomentum;
            }

            state["missionStartedAtMs"] = nowMs;
            state["turnStartedAtMs"] = nowMs;
            state["activeElapsedMs"] = 0L;
            state["agentActiveMs"] = 0L;
            state["backgroundElapsedMs"] = 0L;
            state["llmTotalMs"] = 0L;
            state["llmPhasePlanMs"] = 0L;
            state["llmPhaseGenMs"] = 0L;
            state["llmPhaseWrapMs"] = 0L;
            state["toolTotalMs"] = 0L;
            state["invocationCount"] = 0L;
            state["toolCallCount"] = 0L;
            state["workToolCount"] = 0L;
            state["focusTitle"] = "";
            state["detectedSkillWorkflow"] = "";
            state["hasCreationIntent"] = false;
            state["editsCount"] = 0L;
            state["cmdsAfterEditCount"] = 0L;
            state["heavyCallsCount"] = 0L;
            state["errorCount"] = 0L;
            state["consecutiveErrors"] = 0L;
            state["backgroundActive"] = false;
            state["launchedBackgroundJob"] = false;
            state["status"] = "running";
            state["steps"] = new ArrayList();
            state["autoStages"] = new ArrayList();
            state["recentTools"] = new ArrayList();
            state["inFlightTools"] = new Dictionary<string, object>();
            // Seed non-zero initial LLM sample so even older open UI tabs immediately overwrite previous task's telemetry bar!
            state["pluginBreakdownMs"] = new Dictionary<string, object> { { "LLM Thinking", 250L } };
            state["externalProgress"] = new Dictionary<string, object>();
            state["explicitTargetSec"] = 0L;
            state["explicitTargetSource"] = "";
            state["initialTotalMinSec"] = 0L;
            state["initialTotalMaxSec"] = 0L;
            state["baselineRank"] = 0L;
            state["archetypeRank"] = 0L;
            state["taskArchetype"] = "";
            state["lastRenderedMilestoneKey"] = "";
            state["lastUserInput"] = newUserInput ?? "";
        }

        private static bool HasExplicitSteps(Dictionary<string, object> state)
        {
            var steps = state.ContainsKey("steps") ? state["steps"] as ArrayList : null;
            if (steps == null || steps.Count == 0) return false;
            foreach (object item in steps)
            {
                var s = item as Dictionary<string, object>;
                if (s != null && !GetBool(s, "isAutoStage", false)) return true;
            }
            return false;
        }

        private static bool HasUnfinishedSteps(Dictionary<string, object> state)
        {
            if (!HasExplicitSteps(state)) return false;
            var steps = state.ContainsKey("steps") ? state["steps"] as ArrayList : null;
            if (steps == null || steps.Count == 0) return false;
            foreach (object item in steps)
            {
                var s = item as Dictionary<string, object>;
                if (s == null || GetBool(s, "isAutoStage", false)) continue;
                string st = GetStr(s, "status", "pending");
                if (st != "done" && st != "skipped") return true;
            }
            return false;
        }

        public static int ParseExplicitTargetSeconds(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return 0;
            string s = text.ToLowerInvariant();
            int bestSec = 0;

            // Common Chinese natural expressions
            if (s.Contains("半个小时") || s.Contains("半小时")) bestSec = Math.Max(bestSec, 1800);
            if (s.Contains("一个半小时") || s.Contains("一小时半")) bestSec = Math.Max(bestSec, 5400);
            else if (s.Contains("一个小时") || s.Contains("一小时")) bestSec = Math.Max(bestSec, 3600);
            if (s.Contains("两个小时") || s.Contains("两小时") || s.Contains("二小时")) bestSec = Math.Max(bestSec, 7200);
            if (s.Contains("三个小时") || s.Contains("三小时")) bestSec = Math.Max(bestSec, 10800);

            var cnMinMap = new Dictionary<string, int>
            {
                { "十分钟", 600 }, { "十五分钟", 900 }, { "二十分钟", 1200 },
                { "三十分钟", 1800 }, { "四十五分钟", 2700 }, { "六十分钟", 3600 }, { "九十分钟", 5400 }
            };
            foreach (var kv in cnMinMap)
            {
                if (s.Contains(kv.Key)) bestSec = Math.Max(bestSec, kv.Value);
            }

            // Numeric hours: e.g. "1小时", "1.5 小时", "2 hours", "1hr"
            foreach (Match m in Regex.Matches(s, @"(\d+(?:\.\d+)?)\s*(?:个)?(?:小时|钟头|hours?|hrs?\b)"))
            {
                double v;
                if (double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out v))
                {
                    int sec = (int)Math.Round(v * 3600.0);
                    if (sec >= 60 && sec <= 86400) bestSec = Math.Max(bestSec, sec);
                }
            }

            // Numeric minutes: e.g. "60分钟", "45 min", "30 minutes"
            foreach (Match m in Regex.Matches(s, @"(\d+(?:\.\d+)?)\s*(?:分钟|min(?:ute)?s?\b)"))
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

        private static void InspectToolForExplicitTarget(Dictionary<string, object> state, string toolName, Dictionary<string, object> toolArgs, long nowMs)
        {
            if (toolArgs == null) return;
            int curTarget = (int)GetLong(state, "explicitTargetSec", 0L);
            long missionStart = GetLong(state, "missionStartedAtMs", nowMs);
            int launchOffsetSec = missionStart > 0L && nowMs > missionStart
                ? (int)Math.Min(86400L, (nowMs - missionStart) / 1000L)
                : 0;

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

                long notifTimeout = GetLong(toolArgs, "NotificationTimeoutSeconds", 0L);
                if (cmdTarget == 0 && notifTimeout >= 180 && notifTimeout <= 86400)
                {
                    cmdTarget = (int)notifTimeout;
                }

                if (cmdTarget > 0 || GetBool(toolArgs, "IsDaemon", false))
                {
                    state["launchedBackgroundJob"] = true;
                }
                if (cmdTarget > 0)
                {
                    int totalMissionTarget = launchOffsetSec + cmdTarget;
                    if (totalMissionTarget > curTarget)
                    {
                        state["explicitTargetSec"] = totalMissionTarget;
                        state["explicitTargetSource"] = "command_timeout";
                    }
                }
            }
            else if (toolName == "schedule")
            {
                state["launchedBackgroundJob"] = true;
                long durSec = GetLong(toolArgs, "DurationSeconds", 0L);
                int schedTarget = (durSec >= 120 && durSec <= 86400) ? (int)durSec : 0;

                string cron = GetStr(toolArgs, "CronExpression", "").Trim();
                long maxIter = GetLong(toolArgs, "MaxIterations", 0L);
                if (!string.IsNullOrEmpty(cron) && maxIter > 0)
                {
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
                        state["explicitTargetSec"] = totalMissionTarget;
                        state["explicitTargetSource"] = "schedule";
                    }
                }
            }
        }

        private static void IngestUpdateSteps(Dictionary<string, object> state, Dictionary<string, object> toolArgs, Dictionary<string, object> ewma, long nowMs)
        {
            if (toolArgs == null || !toolArgs.ContainsKey("steps")) return;
            var rawSteps = toolArgs["steps"] as ArrayList;
            if (rawSteps == null) return;

            var prevSteps = state.ContainsKey("steps") ? state["steps"] as ArrayList : null;
            var prevMap = new Dictionary<string, Dictionary<string, object>>();
            long inheritedInitialLlmMs = 0L;
            if (prevSteps != null)
            {
                foreach (object item in prevSteps)
                {
                    var d = item as Dictionary<string, object>;
                    if (d != null)
                    {
                        if (GetBool(d, "isAutoStage", false))
                        {
                            inheritedInitialLlmMs += GetLong(d, "llmMs", 0L);
                            continue;
                        }
                        string t = GetStr(d, "title", "");
                        if (!string.IsNullOrEmpty(t) && !prevMap.ContainsKey(t))
                            prevMap[t] = d;
                    }
                }
            }

            var normalized = new ArrayList();
            bool assignedInheritedLlm = false;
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

                if (!assignedInheritedLlm && inheritedInitialLlmMs > 0L && (status == "in_progress" || status == "done"))
                {
                    llmMs += inheritedInitialLlmMs;
                    assignedInheritedLlm = true;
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
                    durationMs = sumTracked > 0L ? Math.Max(sumTracked, sameTurnWall) : sameTurnWall;
                    subPhase = "已完成";
                    if (status == "done" && durationMs >= 1500L && durationMs <= 600000L)
                    {
                        double defaultCatPrior = GetRawCategoryFallback(category);
                        UpdateEwmaAnchored(ewma, "cat:" + category, durationMs / 1000.0, defaultCatPrior);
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

        private static void UpdateBaselineIfHigherRank(Dictionary<string, object> state, int candidateMinSec, int candidateMaxSec, int rank, string sourceLabel)
        {
            int curRank = (int)GetLong(state, "baselineRank", 0L);
            if (rank > curRank || GetLong(state, "initialTotalMinSec", 0L) <= 0L)
            {
                state["initialTotalMinSec"] = Math.Max(5, candidateMinSec);
                state["initialTotalMaxSec"] = Math.Max(candidateMinSec + 5, candidateMaxSec);
                state["baselineRank"] = rank;
                state["baselineSource"] = sourceLabel;
            }
        }

        private static void RecomputeEta(Dictionary<string, object> state, Dictionary<string, object> ewma, Dictionary<string, object> mlModel, long nowMs)
        {
            string status = GetStr(state, "status", "running");
            int explicitTargetSec = (int)GetLong(state, "explicitTargetSec", 0L);
            long activeElapsedMs = GetLong(state, "activeElapsedMs", 0L);
            long missionStartedAtMs = GetLong(state, "missionStartedAtMs", nowMs);
            long priorSessionSteps = GetLong(state, "cumulativeSessionSteps", 0L);
            double prevMissionSec = Math.Min(260.0, GetDouble(state, "convEwmaSec", (double)GetLong(state, "prevMissionElapsedSec", 0L)));
            string missionPrompt = GetStr(state, "lastUserInput", "");
            int mlPromptSamples = mlModel != null ? (int)GetLong(mlModel, "promptSampleCount", 0L) : 0;
            int mlStepsSamples = mlModel != null ? (int)GetLong(mlModel, "stepsSampleCount", 0L) : 0;
            int mlDynSamples = mlModel != null ? (int)GetLong(mlModel, "dynamicSampleCount", 0L) : 0;
            long invSoFar = GetLong(state, "invocationCount", 0L);
            long toolsSoFar = GetLong(state, "toolCallCount", 0L);
            long heavySoFar = GetLong(state, "heavyCallsCount", 0L);
            long consecutiveErrors = GetLong(state, "consecutiveErrors", 0L);
            bool editedUnverified = GetLong(state, "editsCount", 0L) > 0L && GetLong(state, "cmdsAfterEditCount", 0L) == 0L;
            bool verifiedWrapup = consecutiveErrors == 0L
                                  && GetLong(state, "editsCount", 0L) > 0L
                                  && GetLong(state, "cmdsAfterEditCount", 0L) > 0L
                                  && GetStr(state, "taskArchetype", "") != "remote_sys_ops";

            // For target-anchored / scheduled missions, compare wall-clock mission elapsed against wall-clock target!
            long effectiveElapsedMs = activeElapsedMs;
            if (explicitTargetSec > 0 && missionStartedAtMs > 0L && nowMs >= missionStartedAtMs)
            {
                long missionWallMs = nowMs - missionStartedAtMs;
                if (missionWallMs <= BackgroundGapCapMs)
                {
                    effectiveElapsedMs = Math.Max(activeElapsedMs, missionWallMs);
                    long agentMs = GetLong(state, "agentActiveMs", activeElapsedMs);
                    state["backgroundElapsedMs"] = Math.Max(0L, effectiveElapsedMs - agentMs);
                }
            }

            double elapsedSec = effectiveElapsedMs / 1000.0;
            int elapInt = (int)Math.Round(elapsedSec);

            if (status == "completed")
            {
                if (!HasExplicitSteps(state))
                {
                    var doneStages = BuildAutoMissionStages(state, "已完成", Math.Max(10.0, elapsedSec), "completed");
                    state["steps"] = doneStages;
                    state["autoStages"] = doneStages;
                }
                var prevLiveEta = GetDict(state, "eta");
                int lastConvergedEst = prevLiveEta != null ? (int)GetLong(prevLiveEta, "totalPointSec", elapInt) : elapInt;
                int initMinDone = (int)GetLong(state, "initialTotalMinSec", elapInt);
                int initMaxDone = (int)GetLong(state, "initialTotalMaxSec", elapInt);
                state["eta"] = new Dictionary<string, object>
                {
                    { "progressPercent", 100 },
                    { "elapsedSec", elapInt },
                    { "etaPointSec", 0 },
                    { "etaMinSec", 0 },
                    { "etaMaxSec", 0 },
                    { "totalPointSec", elapInt },
                    { "lastLiveTotalEstSec", lastConvergedEst },
                    { "totalMinSec", elapInt },
                    { "totalMaxSec", elapInt },
                    { "initialTotalMinSec", initMinDone > 0 ? initMinDone : elapInt },
                    { "initialTotalMaxSec", initMaxDone > 0 ? initMaxDone : elapInt },
                    { "explicitTargetSec", explicitTargetSec },
                    { "confidence", "high" },
                    { "mode", "completed" },
                    { "phaseLabel", "整场任务已完成" },
                    { "localStageSummary", "全部阶段已执行完毕" },
                    { "progressBar", RenderBar(100, 16) }
                };
                return;
            }

            var steps = state.ContainsKey("steps") ? state["steps"] as ArrayList : null;
            if (steps != null && steps.Count > 0 && HasExplicitSteps(state))
            {
                string activeModel = GetStr(state, "modelName", "auto");
                double modelMult = GetModelTierMultiplier(activeModel, ewma);
                double completedActualSec = 0.0;
                double completedExpectedSec = 0.0;
                int doneCount = 0;
                int totalCount = steps.Count;
                string activeStepTitle = "";
                string activeStepCatLabel = "";
                string activeStepSubPhase = "";
                int activeStepLocalSec = 0;
                int activeStepExpectedSec = 0;

                double rawEwmaPriorSum = 0.0;
                foreach (object item in steps)
                {
                    var s = item as Dictionary<string, object>;
                    if (s == null) continue;
                    string st = GetStr(s, "status", "pending");
                    string cat = GetStr(s, "category", "default");
                    double priorMean = GetCategoryPriorMean(cat, ewma, modelMult);
                    rawEwmaPriorSum += priorMean;
                }

                // Supervised Model B calibration over structured step plan + context depth + domain features!
                // Prevent double-counting inflation: when workspace category EWMAs are already learned on this host,
                // cap upward multiplier at 1.16x while preserving 0.45x downward de-biasing for lightweight doc/chart tasks!
                bool hasLearnedCatBuckets = ewma != null && (ewma.ContainsKey("cat:coding") || ewma.ContainsKey("cat:verification"));
                double maxUpScale = hasLearnedCatBuckets ? 1.16 : 1.45;
                double[] stepsX = SupervisedEtaEngine.ExtractStepsFeatures(steps, rawEwmaPriorSum, missionPrompt, false, priorSessionSteps, prevMissionSec, activeModel);
                double epStdSteps;
                double mlStepsPredSec = SupervisedEtaEngine.PredictStepsSec(mlModel, stepsX, out epStdSteps);
                double mlStepScale = 1.0;
                if (mlStepsSamples >= 5 && rawEwmaPriorSum > 5.0)
                {
                    double targetBlendedSum = 0.68 * mlStepsPredSec + 0.32 * rawEwmaPriorSum;
                    // For heavy binary PDF/attachment/device pipelines in a fresh session (priorSessionSteps == 0), prevent cold-session depth from discounting step priors below 0.92x
                    double minDownScale = stepsX[13] > 0.5 ? 0.95 : 0.45;
                    mlStepScale = Math.Max(minDownScale, Math.Min(maxUpScale, targetBlendedSum / rawEwmaPriorSum));
                }
                ArrayList mlStepFactors = SupervisedEtaEngine.ExplainTopFactors(mlModel, stepsX, true);

                double inProgOverrunActual = 0.0;
                double inProgOverrunExpected = 0.0;
                foreach (object item in steps)
                {
                    var s = item as Dictionary<string, object>;
                    if (s == null) continue;
                    string st = GetStr(s, "status", "pending");
                    string cat = GetStr(s, "category", "default");
                    double priorMean = GetCategoryPriorMean(cat, ewma, modelMult) * mlStepScale;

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
                    else if (st == "in_progress")
                    {
                        long trkMs = GetLong(s, "llmMs", 0L) + GetLong(s, "coreToolMs", 0L) + GetLong(s, "cmdMs", 0L) + GetLong(s, "pluginMs", 0L);
                        long sStart = GetLong(s, "startedAtMs", nowMs);
                        double wSec = Math.Min(elapsedSec, Math.Max(0.0, (nowMs - sStart) / 1000.0));
                        double curStepSec = Math.Max(trkMs / 1000.0, wSec);
                        if (curStepSec > priorMean * 1.15)
                        {
                            inProgOverrunActual += curStepSec;
                            inProgOverrunExpected += priorMean;
                        }
                    }
                }

                double velocity = 1.0;
                double effActual = completedActualSec + inProgOverrunActual;
                double effExpected = completedExpectedSec + inProgOverrunExpected;
                if (effExpected > 5.0 && effActual > 1.0)
                {
                    // Live session velocity including active step overruns (scales up to 3.6x on deep PDF/network steps)
                    double rawRatio = effActual / effExpected;
                    double dampedRatio = 0.68 * rawRatio + 0.32 * 1.0;
                    velocity = Math.Max(0.55, Math.Min(3.60, dampedRatio));
                }

                double remMeanSec = 0.0;
                double remP80Sec = 0.0;
                double weightedDone = 0.0;
                double weightedTotal = 0.0;
                double unscaledPriorSum = 0.0;

                foreach (object item in steps)
                {
                    var s = item as Dictionary<string, object>;
                    if (s == null) continue;
                    string st = GetStr(s, "status", "pending");
                    string cat = GetStr(s, "category", "default");
                    double rawPrior = GetCategoryPriorMean(cat, ewma, modelMult) * mlStepScale;
                    unscaledPriorSum += rawPrior;

                    double priorMean = rawPrior * velocity;
                    double priorP80 = priorMean * 1.85;
                    int expStepInt = (int)Math.Max(5, Math.Round(priorMean));
                    s["expectedSec"] = expStepInt;
                    weightedTotal += priorMean;

                    if (st == "done" || st == "skipped")
                    {
                        weightedDone += priorMean;
                    }
                    else if (st == "in_progress")
                    {
                        long trackedStepMs = GetLong(s, "llmMs", 0L) + GetLong(s, "coreToolMs", 0L) + GetLong(s, "cmdMs", 0L) + GetLong(s, "pluginMs", 0L);
                        long stStart = GetLong(s, "startedAtMs", nowMs);
                        double wallStepSec = Math.Min(elapsedSec, Math.Max(0.0, (nowMs - stStart) / 1000.0));
                        double stElapsed = Math.Max(trackedStepMs / 1000.0, wallStepSec);

                        if (string.IsNullOrEmpty(activeStepTitle))
                        {
                            activeStepTitle = GetStr(s, "title", "");
                            activeStepCatLabel = GetStr(s, "categoryLabel", TranslateCategory(cat));
                            activeStepSubPhase = GetStr(s, "currentSubPhase", "执行中");
                            activeStepLocalSec = (int)Math.Round(stElapsed);
                            activeStepExpectedSec = expStepInt;
                        }

                        double stepDiff = priorMean - stElapsed;
                        double stepTau = Math.Max(1.0, priorMean * 0.10);
                        double stepSoft = 0.5 * (stepDiff + Math.Sqrt(stepDiff * stepDiff + 4.0 * stepTau * stepTau));
                        double stepTail = stElapsed > priorMean ? Math.Min(45.0, (stElapsed - priorMean) * 0.22) : 0.0;
                        double curRemMean = Math.Max(1.0, stepSoft + stepTail);
                        double curRemP80 = Math.Max(curRemMean * 1.45, priorP80 - stElapsed * 0.5);
                        remMeanSec += curRemMean;
                        remP80Sec += curRemP80;
                        weightedDone += Math.Min(priorMean * 0.92, stElapsed);
                    }
                    else
                    {
                        remMeanSec += priorMean;
                        remP80Sec += priorP80;
                    }
                }

                if (consecutiveErrors > 0)
                {
                    double retryRefSec = activeStepExpectedSec > 0 ? (double)activeStepExpectedSec : 16.0;
                    double retryAddSec = Math.Max(4.0, Math.Min(20.0, retryRefSec * 0.55));
                    remMeanSec += retryAddSec * consecutiveErrors;
                    remP80Sec += retryAddSec * 1.8 * consecutiveErrors;
                }

                int stepPct = weightedTotal > 0.1
                    ? (int)Math.Round((weightedDone / weightedTotal) * 100.0)
                    : (doneCount * 100 / Math.Max(1, totalCount));
                stepPct = Math.Max(5, Math.Min(95, stepPct));

                // Lock tight initial baseline from steps (rank 2) or explicit target (rank 3)
                if (explicitTargetSec > 0)
                {
                    int baseMin = (int)Math.Round(explicitTargetSec * 0.96);
                    int baseMax = (int)Math.Round(explicitTargetSec * 1.06);
                    UpdateBaselineIfHigherRank(state, baseMin, baseMax, 3, "explicit_target");

                    double targetRemMean = elapsedSec < explicitTargetSec
                        ? (explicitTargetSec - elapsedSec)
                        : Math.Max(15.0, (elapsedSec - explicitTargetSec) * 0.15);
                    if (targetRemMean > remMeanSec)
                    {
                        remMeanSec = targetRemMean;
                    }
                }
                else
                {
                    int baseStepMin = (int)Math.Max(10, Math.Round(unscaledPriorSum * 0.89));
                    int baseStepMax = (int)Math.Max(baseStepMin + 6, Math.Round(unscaledPriorSum * 1.14));
                    UpdateBaselineIfHigherRank(state, baseStepMin, baseStepMax, 2, "steps");
                }

                // Split Conformal + Bayesian Epistemic Interval Band
                string confidence = consecutiveErrors > 0
                    ? "low"
                    : ((explicitTargetSec > 0 || (doneCount >= 2 && velocity <= 1.8)) ? "high" : "medium");
                double adaptiveBand = mlStepsSamples >= 5
                    ? SupervisedEtaEngine.GetConformalHalfBandRatio(mlModel, epStdSteps, true)
                    : GetEwmaValue(ewma, "err_band:steps", confidence == "high" ? 0.06 : 0.085);
                adaptiveBand = Math.Max(0.045, Math.Min(0.14, adaptiveBand));

                double lowRatio = explicitTargetSec > 0 ? 0.03 : adaptiveBand * 0.80;
                double highRatio = explicitTargetSec > 0 ? 0.045 : adaptiveBand * 0.95;
                int halfLow = (int)Math.Min(90.0, Math.Max(2.0, Math.Round(remMeanSec * lowRatio)));
                int halfHigh = (int)Math.Min(120.0, Math.Max(3.0, Math.Round(remMeanSec * highRatio + consecutiveErrors * 12.0)));

                if (explicitTargetSec == 0 && mlDynSamples >= 20 && invSoFar >= 2 && elapsedSec >= 5.0)
                {
                    double doneFrac = totalCount > 0 ? ((double)doneCount / totalCount) : 0.0;
                    double[] zSteps = SupervisedEtaEngine.ExtractDynamicRemainingFeatures(
                        remMeanSec, elapsedSec, unscaledPriorSum, invSoFar, toolsSoFar,
                        heavySoFar, editedUnverified, verifiedWrapup, true, doneFrac, consecutiveErrors);
                    double mlDynRem = SupervisedEtaEngine.PredictDynamicRemainingSec(mlModel, zSteps);
                    remMeanSec = 0.65 * mlDynRem + 0.35 * remMeanSec;
                }

                int remPoint = (int)Math.Max(1, Math.Round(remMeanSec));
                int etaMin = Math.Max(1, remPoint - halfLow);
                int etaMax = Math.Max(etaMin + 2, remPoint + halfHigh);
                int totalPoint = elapInt + remPoint;
                int totalMin = elapInt + etaMin;
                int totalMax = elapInt + etaMax;

                int timePct = totalPoint > 0
                    ? (int)Math.Round((elapsedSec / (double)totalPoint) * 100.0)
                    : stepPct;
                int finalPct = explicitTargetSec > 0
                    ? (int)Math.Round(0.68 * timePct + 0.32 * stepPct)
                    : (int)Math.Round(0.58 * timePct + 0.42 * stepPct);

                // Unfinished step ceiling: never display 90%+ when multiple steps in update_steps haven't even completed!
                int stepCap = 96;
                if (explicitTargetSec == 0 && totalCount >= 2 && doneCount < totalCount)
                {
                    int countCap = (int)Math.Round(((doneCount + 0.88) / (double)totalCount) * 100.0);
                    stepCap = Math.Min(95, Math.Max(countCap, stepPct + 7));
                }
                finalPct = Math.Max(2, Math.Min(stepCap, finalPct));

                // Scope-aware bounded ratchet: only smooth minor dips (<= 6%) within the same structured step count;
                // never inherit an inflated pre-plan unstructured 94% when update_steps first arrives!
                int prevPctStep = GetPrevStructuredProgressPercent(state, totalCount);
                if (finalPct < prevPctStep && prevPctStep <= finalPct + 6 && prevPctStep < stepCap)
                {
                    finalPct = prevPctStep;
                }

                string phaseLabel = !string.IsNullOrEmpty(activeStepTitle)
                    ? string.Format("{0}/{1} · {2}", Math.Min(totalCount, doneCount + 1), totalCount, activeStepTitle)
                    : string.Format("已完成 {0}/{1} 步", doneCount, totalCount);

                string localStageSummary = !string.IsNullOrEmpty(activeStepTitle)
                    ? string.Format("{0} · {1} · 本步已用 {2} / 预计 ~{3}", activeStepCatLabel, activeStepSubPhase, FormatDuration(activeStepLocalSec), FormatDuration(activeStepExpectedSec))
                    : string.Format("已完成 {0}/{1} 个阶段", doneCount, totalCount);

                state["eta"] = new Dictionary<string, object>
                {
                    { "progressPercent", finalPct },
                    { "stepProgressPercent", stepPct },
                    { "elapsedSec", elapInt },
                    { "etaPointSec", remPoint },
                    { "etaMinSec", etaMin },
                    { "etaMaxSec", etaMax },
                    { "totalPointSec", totalPoint },
                    { "totalMinSec", totalMin },
                    { "totalMaxSec", totalMax },
                    { "initialTotalMinSec", (int)GetLong(state, "initialTotalMinSec", totalMin) },
                    { "initialTotalMaxSec", (int)GetLong(state, "initialTotalMaxSec", totalMax) },
                    { "baselineSource", GetStr(state, "baselineSource", "steps") },
                    { "explicitTargetSec", explicitTargetSec },
                    { "confidence", confidence },
                    { "velocityFactor", Math.Round(velocity, 2) },
                    { "doneSteps", doneCount },
                    { "totalSteps", totalCount },
                    { "mode", explicitTargetSec > 0 ? "target_anchored_steps" : (mlStepsSamples >= 5 ? "supervised_bayesian_steps" : "step_weighted") },
                    { "mlActive", mlStepsSamples >= 5 },
                    { "mlSampleCount", mlPromptSamples },
                    { "mlPredTotalSec", (int)Math.Round(mlStepsPredSec) },
                    { "mlTopFactors", mlStepFactors },
                    { "phaseLabel", phaseLabel },
                    { "localStageSummary", localStageSummary },
                    { "progressBar", RenderBar(finalPct, 16) }
                };
                return;
            }

            // Tier 2: Supervised Log-Bayesian Ridge + Heavy-Tail Archetype Survival
            string modelName = GetStr(state, "modelName", "auto");
            string archetype = DetectEffectiveArchetype(state);
            state["taskArchetype"] = archetype;
            bool creationIntent = GetBool(state, "hasCreationIntent", false) || HasCreationPromptIntent(missionPrompt)
                                  || archetype == "generative_visual" || archetype == "code_build" || archetype == "quick_make";
            if (archetype == "short_qa" || archetype == "qa_plan" || archetype == "inspect_audit") creationIntent = false;
            state["hasCreationIntent"] = creationIntent;

            string ewmaTurnKey = "turn_" + archetype + ":" + modelName;
            double defaultArchSec = GetArchetypeDefaultSec(archetype, modelName);
            double ewmaTurnSec = GetEwmaValue(ewma, ewmaTurnKey, defaultArchSec);
            // Guard unstructured turn bucket against historical multi-step mega-turn pollution
            ewmaTurnSec = Math.Max(defaultArchSec * 0.68, Math.Min(defaultArchSec * 1.28, ewmaTurnSec));
            if (archetype == "short_qa" && (modelName ?? "").ToLowerInvariant().Contains("high"))
            {
                ewmaTurnSec = Math.Max(48.0, ewmaTurnSec);
            }

            double[] promptX = SupervisedEtaEngine.ExtractPromptFeatures(ewmaTurnSec, missionPrompt, false, priorSessionSteps, prevMissionSec, modelName);
            double epStdPrompt;
            double mlPromptPredSec = SupervisedEtaEngine.PredictPromptSec(mlModel, promptX, out epStdPrompt);
            double mlWeight = (archetype == "generative_visual" || archetype == "remote_sys_ops" || archetype == "short_qa") ? 0.38 : 0.75;
            double baseTurnSec = mlPromptSamples >= 5
                ? (mlWeight * mlPromptPredSec + (1.0 - mlWeight) * ewmaTurnSec)
                : ewmaTurnSec;
            if (archetype == "generative_visual" || archetype == "remote_sys_ops")
            {
                baseTurnSec = Math.Max(defaultArchSec * 0.88, baseTurnSec);
            }
            else if (archetype == "short_qa")
            {
                baseTurnSec = Math.Max(defaultArchSec * 0.85, Math.Min(defaultArchSec * 1.25, baseTurnSec));
            }
            ArrayList mlPromptFactors = SupervisedEtaEngine.ExplainTopFactors(mlModel, promptX, false);
            string inferredPhase = InferTrajectoryPhase(state);

            double expectedTurnSec = explicitTargetSec > 0 ? (double)explicitTargetSec : baseTurnSec;

            // Live invocation burn-rate blending: once >=3 invocations have run, anchor expected total to observed per-invocation pace
            if (explicitTargetSec == 0 && invSoFar >= 3L && elapsedSec >= 40.0)
            {
                double secPerInv = elapsedSec / (double)invSoFar;
                double estRemInvs = archetype == "remote_sys_ops"
                    ? Math.Max(2.2, 10.5 - invSoFar * 0.75)
                    : Math.Max(1.4, 6.5 - invSoFar * 0.65);
                double paceTotalSec = elapsedSec + Math.Min(240.0, secPerInv * estRemInvs);
                expectedTurnSec = 0.50 * expectedTurnSec + 0.50 * paceTotalSec;
            }

            // Heavy-tail Pareto / Softplus conditional remaining time + capped retry penalty (eliminates +175s yo-yo jumps on grep/SSH non-zero exit codes!)
            double diff = expectedTurnSec - elapsedSec;
            double tau = explicitTargetSec > 0 ? Math.Max(6.0, expectedTurnSec * 0.035) : Math.Max(2.0, expectedTurnSec * 0.085);
            double softRem = 0.5 * (diff + Math.Sqrt(diff * diff + 4.0 * tau * tau));
            double overrunSlope = explicitTargetSec > 0 ? 0.12 : 0.48;
            double overrunTail = elapsedSec > expectedTurnSec * 0.85
                ? Math.Max(0.0, elapsedSec - expectedTurnSec * 0.85) * overrunSlope
                : 0.0;
            long cappedErrs = Math.Min(2L, consecutiveErrors);
            double errAddUnstruct = cappedErrs > 0 ? Math.Max(6.0, Math.Min(16.0, expectedTurnSec * 0.10)) * cappedErrs : 0.0;
            double remSurvivalMean = Math.Max(2.0, softRem + overrunTail + errAddUnstruct);
            bool awaitingFirstDeliverable = explicitTargetSec == 0 && creationIntent && GetLong(state, "editsCount", 0L) == 0L && heavySoFar == 0L;
            if (explicitTargetSec == 0 && mlDynSamples >= 20 && invSoFar >= 2 && elapsedSec >= 5.0 && elapsedSec <= expectedTurnSec * 1.10
                && !(archetype == "generative_visual" && awaitingFirstDeliverable)
                && archetype != "remote_sys_ops")
            {
                // Pass 0 for error count into Model C because errAddUnstruct already accounts for retry overhead (no double-counting!)
                double[] zDyn = SupervisedEtaEngine.ExtractDynamicRemainingFeatures(
                    remSurvivalMean, elapsedSec, expectedTurnSec, invSoFar, toolsSoFar,
                    heavySoFar, editedUnverified, verifiedWrapup, false, 0.0, 0L);
                double mlDynRem = SupervisedEtaEngine.PredictDynamicRemainingSec(mlModel, zDyn);
                remSurvivalMean = 0.55 * mlDynRem + 0.45 * remSurvivalMean;
            }
            if (awaitingFirstDeliverable)
            {
                remSurvivalMean = Math.Max(remSurvivalMean, 22.0);
            }
            else if (explicitTargetSec == 0 && archetype == "generative_visual" && GetLong(state, "editsCount", 0L) >= 1L)
            {
                double postArtifactRem = consecutiveErrors > 0 ? 36.0 : (GetLong(state, "editsCount", 0L) >= 2L ? 14.0 : 22.0);
                remSurvivalMean = Math.Min(remSurvivalMean, postArtifactRem);
            }

            // EMA smooth total estimate across adjacent turns within the same archetype so single command retries never swing TotalEst by +-100s
            var prevEtaUnstruct = GetDict(state, "eta");
            int archRank = GetArchetypeRank(archetype);
            int prevArchRank = (int)GetLong(state, "archetypeRank", -1L);
            if (explicitTargetSec == 0 && prevEtaUnstruct != null && archRank == prevArchRank && GetLong(prevEtaUnstruct, "totalSteps", 0L) == 0L)
            {
                double prevTotSec = (double)GetLong(prevEtaUnstruct, "totalPointSec", 0L);
                double rawTotSec = elapsedSec + remSurvivalMean;
                if (prevTotSec > 20.0 && !(archetype == "generative_visual" && GetLong(state, "editsCount", 0L) >= 1L))
                {
                    double smoothedTot = 0.58 * prevTotSec + 0.42 * rawTotSec;
                    remSurvivalMean = Math.Max(4.0, smoothedTot - elapsedSec);
                }
            }

            bool hasLearnedTurnPrior = (ewma != null && ewma.ContainsKey(ewmaTurnKey)) || mlPromptSamples >= 5;
            double unstructBand = mlPromptSamples >= 5
                ? SupervisedEtaEngine.GetConformalHalfBandRatio(mlModel, epStdPrompt, false)
                : GetEwmaValue(ewma, "err_band:unstructured", hasLearnedTurnPrior ? 0.14 : 0.18);
            // Honest wider prediction interval for open-ended unstructured tasks (±15%-24% instead of fake ±9s!)
            double minBand = (archetype == "remote_sys_ops" || archetype == "code_build") ? 0.17 : 0.12;
            unstructBand = Math.Max(minBand, Math.Min(0.26, unstructBand));

            if (explicitTargetSec > 0)
            {
                UpdateBaselineIfHigherRank(state, (int)Math.Round(explicitTargetSec * 0.96), (int)Math.Round(explicitTargetSec * 1.05), 3, "explicit_target");
            }
            else if ((archRank > prevArchRank && invSoFar <= 2 && elapsedSec <= 45.0) || GetLong(state, "initialTotalMinSec", 0L) <= 0L)
            {
                int initHalfLow = (int)Math.Min(75.0, Math.Max(5.0, Math.Round(baseTurnSec * unstructBand * 0.90)));
                int initHalfHigh = (int)Math.Min(95.0, Math.Max(7.0, Math.Round(baseTurnSec * unstructBand * 1.15)));
                int basePoint = (int)Math.Max(15, Math.Round(baseTurnSec));
                state["initialTotalMinSec"] = Math.Max(10, basePoint - initHalfLow);
                state["initialTotalMaxSec"] = basePoint + initHalfHigh;
                state["baselineRank"] = 1;
                state["archetypeRank"] = archRank;
                state["baselineSource"] = archetype;
            }
            else if (archRank > prevArchRank)
            {
                state["archetypeRank"] = archRank;
            }

            int fallbackPct = (int)Math.Round((elapsedSec / Math.Max(1.0, elapsedSec + remSurvivalMean)) * 100.0);
            if (awaitingFirstDeliverable && fallbackPct > 56)
            {
                fallbackPct = Math.Min(68, 56 + (int)Math.Round(12.0 * (1.0 - Math.Exp(-(fallbackPct - 56) / 22.0))));
            }
            fallbackPct = Math.Max(2, Math.Min(95, fallbackPct));
            int prevFbPct = archRank > prevArchRank ? 0 : GetPrevUnstructuredProgressPercent(state);
            int maxRatchet = awaitingFirstDeliverable ? 68 : 95;
            // Apply bounded non-decreasing hold INCLUDING during retries (<= +8% slack) so chat bars never drop 42% -> 39%!
            if (fallbackPct < prevFbPct && prevFbPct <= fallbackPct + 8 && prevFbPct < maxRatchet)
            {
                fallbackPct = prevFbPct;
            }
            bool isOverrunning = explicitTargetSec == 0 && elapsedSec > expectedTurnSec * 1.18;
            string fallbackConf = (consecutiveErrors > 0 || isOverrunning || status == "retrying")
                ? "low"
                : (explicitTargetSec > 0 ? "high" : "medium");

            var ext = GetDict(state, "externalProgress");
            if (ext != null && ext.ContainsKey("percent"))
            {
                int extPct = (int)GetLong(ext, "percent", fallbackPct);
                fallbackPct = Math.Max(5, Math.Min(98, extPct));
                inferredPhase = GetStr(ext, "label", inferredPhase);
                fallbackConf = "medium";
            }

            int fbRemPoint = (int)Math.Max(2, Math.Round(remSurvivalMean));
            double bandScale = isOverrunning ? Math.Max(0.22, unstructBand * 1.8) : unstructBand;
            int fbHalfLow = (int)Math.Min(90.0, Math.Max(2.0, Math.Round(remSurvivalMean * (explicitTargetSec > 0 ? 0.03 : bandScale * 0.85))));
            int fbHalfHigh = (int)Math.Min(120.0, Math.Max(3.0, Math.Round(remSurvivalMean * (explicitTargetSec > 0 ? 0.045 : bandScale * 1.15) + consecutiveErrors * 10.0)));
            int fbMin = Math.Max(1, fbRemPoint - fbHalfLow);
            int fbMax = Math.Max(fbMin + 2, fbRemPoint + fbHalfHigh);
            int fbTotalPoint = elapInt + fbRemPoint;
            int fbTotalMin = elapInt + fbMin;
            int fbTotalMax = elapInt + fbMax;

            // Write auto-synthesized whole-mission pipeline stages into BOTH steps and autoStages
            var liveAutoStages = BuildAutoMissionStages(state, inferredPhase, baseTurnSec, status);
            state["steps"] = liveAutoStages;
            state["autoStages"] = liveAutoStages;

            state["eta"] = new Dictionary<string, object>
            {
                { "progressPercent", fallbackPct },
                { "elapsedSec", elapInt },
                { "etaPointSec", fbRemPoint },
                { "etaMinSec", fbMin },
                { "etaMaxSec", fbMax },
                { "totalPointSec", fbTotalPoint },
                { "totalMinSec", fbTotalMin },
                { "totalMaxSec", fbTotalMax },
                { "initialTotalMinSec", (int)GetLong(state, "initialTotalMinSec", fbTotalMin) },
                { "initialTotalMaxSec", (int)GetLong(state, "initialTotalMaxSec", fbTotalMax) },
                { "baselineSource", GetStr(state, "baselineSource", "unstructured") },
                { "explicitTargetSec", explicitTargetSec },
                { "awaitingDeliverable", awaitingFirstDeliverable },
                { "confidence", fallbackConf },
                { "mode", explicitTargetSec > 0 ? "target_anchored_survival" : (mlPromptSamples >= 5 ? "supervised_bayesian_prompt" : "trajectory_survival") },
                { "mlActive", mlPromptSamples >= 5 },
                { "mlSampleCount", mlPromptSamples },
                { "mlPredTotalSec", (int)Math.Round(mlPromptPredSec) },
                { "mlTopFactors", mlPromptFactors },
                { "phaseLabel", inferredPhase },
                { "localStageSummary", "当前动作: " + GetStr(state, "currentActivity", inferredPhase) },
                { "progressBar", RenderBar(fallbackPct, 16) }
            };
        }

        private static string BuildOptionalMilestoneMarkdown(Dictionary<string, object> state, int invNum, JavaScriptSerializer serializer)
        {
            var eta = GetDict(state, "eta");
            if (eta == null || eta.Count == 0) return "{}";

            int totalSteps = (int)GetLong(eta, "totalSteps", 0L);
            int doneSteps = (int)GetLong(eta, "doneSteps", 0L);
            long elapsedSec = GetLong(state, "activeElapsedMs", 0L) / 1000L;

            string milestoneKey = "";
            if (totalSteps > 0 && invNum > 0)
            {
                milestoneKey = string.Format("step:{0}/{1}", doneSteps, totalSteps);
            }
            else if (elapsedSec >= 75)
            {
                milestoneKey = string.Format("time:{0}", elapsedSec / 90);
            }

            if (string.IsNullOrEmpty(milestoneKey)) return "{}";
            string prevKey = GetStr(state, "lastRenderedMilestoneKey", "");
            if (milestoneKey == prevKey) return "{}";

            state["lastRenderedMilestoneKey"] = milestoneKey;

            int pct = (int)GetLong(eta, "progressPercent", 10L);
            string bar = GetStr(eta, "progressBar", RenderBar(pct, 16));
            string phase = GetStr(eta, "phaseLabel", "执行中");
            string localSummary = GetStr(eta, "localStageSummary", "");
            int minSec = (int)GetLong(eta, "etaMinSec", 15L);
            int maxSec = (int)GetLong(eta, "etaMaxSec", 45L);
            int totMinSec = (int)GetLong(eta, "totalMinSec", (int)elapsedSec + minSec);
            int totMaxSec = (int)GetLong(eta, "totalMaxSec", (int)elapsedSec + maxSec);
            int initMinSec = (int)GetLong(eta, "initialTotalMinSec", totMinSec);
            int initMaxSec = (int)GetLong(eta, "initialTotalMaxSec", totMaxSec);
            string conf = TranslateConfidence(GetStr(eta, "confidence", "medium"));
            string statusIcon = GetStr(state, "status", "running") == "retrying" ? "⚠️" : "⏳";

            string markdown = string.Format(
                "{0} **整场任务总进度** `{1}` **{2}%** ｜ **预计总耗时** **~{3}–{4}** *(初始基线 ~{5}–{6})* · **已耗时** **{7}** · **总剩余** **~{8}–{9}**\n↳ **当前阶段** ({10}) · {11} · 置信度: **{12}**",
                statusIcon,
                bar,
                pct,
                FormatDuration(totMinSec),
                FormatDuration(totMaxSec),
                FormatDuration(initMinSec),
                FormatDuration(initMaxSec),
                FormatDuration((int)elapsedSec),
                FormatDuration(minSec),
                FormatDuration(maxSec),
                phase,
                localSummary,
                conf
            );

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
            // 1. Deployment / Git release steps first (e.g. "发布版本与回测报告", "推送至 GitHub")
            string[] deployKw = { "部署", "推送", "发布", "打包", "热更新", "deploy", "push", "publish", "release" };
            foreach (string k in deployKw) if (lower.Contains(k)) return "deployment";

            // 1.5 Binary PDF / scanned form parsing, coordinate overlay & visual page verification (~125-220s Python PDF scripting per step, NOT 30s lightweight markdown!)
            if (ContainsAnyPrompt(lower, "pdf", "坐标", "印章", "考核表", "表单", "矢量")
                && ContainsAnyPrompt(lower, "解析", "坐标", "填写", "合成", "矢量", "渲染", "逐页", "视觉", "校验"))
            {
                return "coding";
            }

            // 2. Document, visualization chart, report & conclusion steps (avoid misclassifying "生成实测对比图表/报告" as a 103s verification suite!)
            string[] docKw = { "语法", "教案", "试卷", "题库", "练习", "专题", "文档", "文章", "排版", "简历", "翻译", "总结", "汇报", "图表", "可视化", "结论", "报告", "pdf", "docx", "ppt", "markdown", "readme", "worksheet", "grammar", "chart", "report" };
            foreach (string k in docKw) if (lower.Contains(k)) return "content";

            // 3. Authoring scripts or code (avoid misclassifying "构建测试脚本" as running a full soak suite!)
            if ((lower.Contains("脚本") || lower.Contains("script")) && (lower.Contains("构建") || lower.Contains("编写") || lower.Contains("创建") || lower.Contains("实现")))
                return "coding";

            // 4. Research / data scanning / analysis
            string[] resKw = { "调研", "探索", "分析", "审计", "排查", "定位", "诊断", "读取", "检索", "采集", "扫描", "research", "inspect", "audit", "explore", "analyze", "search", "read" };
            foreach (string k in resKw) if (lower.Contains(k)) return "research";

            // 5. Execution of compilation, benchmarks, tests & verification
            string[] verifyKw = { "测试", "压测", "实测", "校准", "基准", "回归", "断言", "对比", "构建", "编译", "验证", "仿真", "求解", "检查", "巡检", "回测", "test", "stress", "benchmark", "calibrat", "build", "compile", "verify", "lint", "fea", "sim" };
            foreach (string k in verifyKw) if (lower.Contains(k)) return "verification";

            // 6. Code implementation & refactoring
            string[] codeKw = { "编写", "实现", "修改", "修复", "重构", "升级", "调优", "迭代", "创建", "设计", "开发", "初始化", "implement", "write", "edit", "fix", "refactor", "upgrade", "tune", "create", "author", "scaffold" };
            foreach (string k in codeKw) if (lower.Contains(k)) return "coding";

            return "default";
        }

        private static double GetRawCategoryFallback(string category)
        {
            if (category == "content") return 22.0;
            if (category == "research") return 22.0;
            if (category == "coding") return 42.0;
            if (category == "verification") return 48.0;
            if (category == "deployment") return 25.0;
            return 32.0;
        }

        private static double GetModelTierMultiplier(string modelName, Dictionary<string, object> ewma)
        {
            string m = (modelName ?? "").ToLowerInvariant();
            double tierMult = 1.15;
            if (m.Contains("flash-lite") || m.Contains("flash_lite")) tierMult = 0.65;
            else if (m.Contains("flash") || m.Contains("hydrogen-low")) tierMult = 0.80;
            else if (m.Contains("xhigh") || m.Contains("high")) tierMult = 1.55;
            else if (m.Contains("medium") || m.Contains("pro") || m.Contains("neon") || m.Contains("carbon")) tierMult = 1.25;

            if (ewma != null && ewma.ContainsKey("model:" + modelName))
            {
                double learnedCallSec = GetEwmaValue(ewma, "model:" + modelName, 14.0);
                // Blend static tier multiplier with learned model latency relative to 13s reference
                double learnedMult = Math.Max(0.65, Math.Min(2.1, learnedCallSec / 13.0));
                return Math.Round(0.5 * tierMult + 0.5 * learnedMult, 2);
            }
            return tierMult;
        }

        private static double GetCategoryPriorMean(string category, Dictionary<string, object> ewma, double modelMult)
        {
            double rawBase = GetRawCategoryFallback(category) * modelMult;
            if (ewma != null && ewma.ContainsKey("cat:" + category))
            {
                double learned = GetEwmaValue(ewma, "cat:" + category, rawBase);
                // Learned category EWMA is already measured on this workspace & model; use it directly without static inflation
                return Math.Max(3.0, learned);
            }
            return rawBase;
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

        private static int GetPrevStructuredProgressPercent(Dictionary<string, object> state, int currentTotalSteps)
        {
            var prevEta = GetDict(state, "eta");
            if (prevEta == null) return 0;
            int prevTotalSteps = (int)GetLong(prevEta, "totalSteps", 0L);
            // Never carry over pre-plan unstructured percentage (prevTotalSteps == 0) or when plan expanded with new steps!
            if (prevTotalSteps <= 0 || currentTotalSteps > prevTotalSteps) return 0;
            int p = (int)GetLong(prevEta, "progressPercent", 0L);
            return p >= 100 ? 0 : p;
        }

        private static int GetPrevUnstructuredProgressPercent(Dictionary<string, object> state)
        {
            var prevEta = GetDict(state, "eta");
            if (prevEta == null) return 0;
            if (GetLong(prevEta, "totalSteps", 0L) > 0L) return 0;
            int p = (int)GetLong(prevEta, "progressPercent", 0L);
            return p >= 100 ? 0 : p;
        }

        private static void RecordPhaseLlmMs(Dictionary<string, object> state, long durMs)
        {
            if (durMs <= 0L) return;
            long workCalls = state.ContainsKey("workToolCount") ? GetLong(state, "workToolCount", 0L) : GetLong(state, "toolCallCount", 0L);
            long edits = GetLong(state, "editsCount", 0L);
            long cmdsAfter = GetLong(state, "cmdsAfterEditCount", 0L);
            if (workCalls == 0L)
            {
                state["llmPhasePlanMs"] = GetLong(state, "llmPhasePlanMs", 0L) + durMs;
            }
            else if (edits == 0L && cmdsAfter == 0L)
            {
                state["llmPhaseGenMs"] = GetLong(state, "llmPhaseGenMs", 0L) + durMs;
            }
            else
            {
                state["llmPhaseWrapMs"] = GetLong(state, "llmPhaseWrapMs", 0L) + durMs;
            }
        }

        private static void InspectToolForSkillWorkflow(Dictionary<string, object> state, string toolName, Dictionary<string, object> toolArgs)
        {
            if (toolName == "read_file" && toolArgs != null)
            {
                string p = GetStr(toolArgs, "Path", "").ToLowerInvariant().Replace('\\', '/');
                if (p.Contains("skill.md") || p.Contains("/skills/"))
                {
                    if (ContainsAnyPrompt(p, "generative_ui", "mcp-app-development", "/theme/", "canva", "figma"))
                    {
                        state["detectedSkillWorkflow"] = "generative_visual";
                        state["hasCreationIntent"] = true;
                    }
                    else if (ContainsAnyPrompt(p, "cad-", "gemcad-", "easyeda", "robotics"))
                    {
                        if (GetStr(state, "detectedSkillWorkflow", "") != "generative_visual")
                        {
                            state["detectedSkillWorkflow"] = "cad_cae";
                            state["hasCreationIntent"] = true;
                        }
                    }
                    else if (ContainsAnyPrompt(p, "run-workflow", "swarm", "tavily-research", "netlify-database", "netlify-server", "netlify-mcp-servers"))
                    {
                        if (string.IsNullOrEmpty(GetStr(state, "detectedSkillWorkflow", "")))
                        {
                            state["detectedSkillWorkflow"] = "deep_engineering";
                        }
                    }
                    else if (string.IsNullOrEmpty(GetStr(state, "detectedSkillWorkflow", "")))
                    {
                        state["detectedSkillWorkflow"] = "standard_skill";
                    }
                }
            }
            else if (toolName == "invoke_subagent" && toolArgs != null)
            {
                string tName = GetStr(toolArgs, "TypeName", "").ToLowerInvariant();
                if (tName == "image-generator" || tName == "browser")
                {
                    state["hasCreationIntent"] = true;
                }
            }
        }

        private static bool HasCreationPromptIntent(string prompt)
        {
            string s = (prompt ?? "").ToLowerInvariant();
            if (string.IsNullOrEmpty(s)) return false;
            return ContainsAnyPrompt(s,
                "画", "绘", "设计", "制作", "做个", "做一个", "写个", "写一个", "生成", "创建",
                "修改", "修复", "实现", "编写", "重构", "升级", "开发", "开始", "继续", "做起来",
                "draw", "render", "create", "implement", "fix", "refactor", "build");
        }

        private static int GetArchetypeRank(string archetype)
        {
            if (archetype == "remote_sys_ops") return 4;
            if (archetype == "generative_visual") return 4;
            if (archetype == "code_build") return 3;
            if (archetype == "quick_make") return 2;
            if (archetype == "short_qa") return 0;
            return 1;
        }

        private static string DetectPromptArchetype(string prompt)
        {
            string s = (prompt ?? "").ToLowerInvariant().Trim();
            if (string.IsNullOrEmpty(s)) return "qa_plan";

            // 1. Remote SSH / NUC / embedded board / hardware & driver / historical archive archaeology (~3.5m-6m)
            bool isRemoteOrDeviceOps = ContainsAnyPrompt(s, "nuc", "ssh", "jetson", "树莓派", "开发板", "服务器", "工控机", "远程连接", "动捕")
                || (ContainsAnyPrompt(s, "打印机", "驱动", "网卡", "端口", "局域网") && ContainsAnyPrompt(s, "没法", "无法", "找不到", "连不上", "失败", "报错", "安装"))
                || (ContainsAnyPrompt(s, "找一找", "找一下", "查一查", "之前有没有") && ContainsAnyPrompt(s, "个月前", "以前", "历史", "备份", "压缩包", "zip"));
            if (isRemoteOrDeviceOps)
                return "remote_sys_ops";

            // 2. Existing binary PDF / uploaded attachment parsing, form-filling & document synthesis (~3m-5m)
            bool isAttachmentOrPdfEng = ContainsAnyPrompt(s, "@[", "这个pdf", "这份pdf", "填写意见", "生成pdf版本", "转成pdf", "考核意见", "考核表");
            if (isAttachmentOrPdfEng)
                return "code_build";

            bool isMechFastPart = ContainsAnyPrompt(s, "小垫片", "垫片", "螺栓", "螺母", "外径", "内径", "倒角", "公差")
                                  && ContainsAnyPrompt(s, "mm", "step", "stl", "尽快", "快速", "简单");
            bool isCreativeVisual = !isMechFastPart && (
                ContainsAnyPrompt(s, "画一个", "画一只", "画一幅", "画个", "绘制", "插画", "动画", "交互式", "看板", "仪表盘", "小游戏", "可视化组件", "generative_ui", "canvas")
                || (ContainsAnyPrompt(s, "画", "设计", "制作", "做一个", "做个", "写一个") && ContainsAnyPrompt(s, "svg", "网页", "界面", "页面", "前端", "海报", "图标", "自行车", "人物", "动物", "场景"))
            );
            if (isCreativeVisual)
                return "generative_visual";

            // Brief yes/no or status check-in question (e.g. "接下来我们还要进行多轮测试吗", ~9-24s)
            bool hasHardAction = ContainsAnyPrompt(s, "修改", "修复", "实现", "开发", "编写", "重构", "升级", "编译", "构建", "压测", "实测", "推送", "部署", "生成", "创建", "画");
            if (!hasHardAction && s.Length <= 22 && ContainsAnyPrompt(s, "?", "？", "吗", "呢"))
                return "short_qa";

            // Deep post-mortem / root-cause audit prompts ("帮我好好分析一下问题") read multiple logs & transcripts (~75-140s)
            if (ContainsAnyPrompt(s, "分析一下问题", "好好分析", "排查一下原因", "定位根因"))
                return "quick_make";

            string[] planOrQaMarkers = {
                "规划", "构思", "设计一个", "方案", "总结", "举例", "为什么", "为啥",
                "咋样", "怎么样", "是什么", "怎么理解", "解释", "介绍", "对比", "区别",
                "准确率", "思路", "建议", "plan", "propose", "explain", "summarize", "why "
            };
            bool hasPlanSignal = false;
            foreach (string m in planOrQaMarkers)
            {
                if (s.Contains(m)) { hasPlanSignal = true; break; }
            }

            string[] immediateExecMarkers = {
                "立即执行", "直接修改并推送", "帮我装到", "开始执行", "立刻改", "热更新推送", "编译并推送"
            };
            bool hasImmediateExec = false;
            foreach (string em in immediateExecMarkers)
            {
                if (s.Contains(em)) { hasImmediateExec = true; break; }
            }

            if (hasPlanSignal && !hasImmediateExec)
                return "qa_plan";

            string[] inspectMarkers = { "排查", "查一下", "看看日志", "检查一下", "读取", "搜索", "调研" };
            foreach (string im in inspectMarkers)
            {
                if (s.Contains(im) && !hasImmediateExec) return "inspect_audit";
            }

            // Short execution trigger ("开始", "继续", "做起来") inherits full engineering build tier
            if (s.Length <= 16 && ContainsAnyPrompt(s, "开始", "继续", "做起来", "开干", "搞起来"))
                return "code_build";

            bool hasHeavyPipeline = ContainsAnyPrompt(s, "编译", "构建", "压测", "实测", "回测", "重构", "升级", "推送", "部署", "发布", "多步", "全面", "监督学习", "refactor", "benchmark", "deploy");
            bool hasQuickMake = isMechFastPart || ContainsAnyPrompt(s, "小垫片", "零件", "尽快", "快速", "简单", "生成一份", "生成一个", "写个", "脚本", "速查", "指南");
            if (hasQuickMake && !hasHeavyPipeline)
                return "quick_make";

            // System / device / driver / network troubleshooting prompts involve multi-command diagnosis & configuration (~2.5m-5m)
            if (ContainsAnyPrompt(s, "打印机", "驱动", "网卡", "端口", "局域网") && ContainsAnyPrompt(s, "没法", "无法", "找不到", "连不上", "失败", "报错", "安装"))
                return "code_build";

            string[] codeMarkers = { "修改", "修复", "实现", "编写", "重构", "升级", "编译", "部署", "推送", "画", "生成", "安装", "配置", "解决", "fix", "implement", "refactor" };
            foreach (string cm in codeMarkers)
            {
                if (s.Contains(cm)) return hasHeavyPipeline ? "code_build" : "quick_make";
            }

            return "qa_plan";
        }

        private static bool ContainsAnyPrompt(string text, params string[] kws)
        {
            if (string.IsNullOrEmpty(text)) return false;
            for (int i = 0; i < kws.Length; i++) if (text.Contains(kws[i])) return true;
            return false;
        }

        private static bool IsZeroCostMetaTool(string toolName)
        {
            if (string.IsNullOrEmpty(toolName)) return false;
            return toolName == "update_focus"
                || toolName == "update_steps"
                || toolName == "send_message"
                || toolName == "manage_task"
                || toolName == "manage_subagents"
                || toolName.StartsWith("mcp_task-eta_");
        }

        private static string DetectActualArchetype(Dictionary<string, object> state)
        {
            long workCalls = state.ContainsKey("workToolCount")
                ? GetLong(state, "workToolCount", 0L)
                : GetLong(state, "toolCallCount", 0L);
            if (workCalls == 0L) return "qa_plan";

            var recent = state.ContainsKey("recentTools") ? state["recentTools"] as ArrayList : null;
            string curTool = GetStr(state, "currentToolName", "");
            bool hasMutateOrCmd = (curTool == "edit_file" || curTool == "write_file" || curTool == "run_command");
            if (recent != null)
            {
                foreach (object r in recent)
                {
                    string rt = Convert.ToString(r);
                    if (rt == "edit_file" || rt == "write_file" || rt == "run_command")
                    {
                        hasMutateOrCmd = true;
                        break;
                    }
                }
            }
            if (HasExplicitSteps(state)) return "code_build";
            if (hasMutateOrCmd)
            {
                string promptLow = GetStr(state, "lastUserInput", "").ToLowerInvariant();
                long edits = GetLong(state, "editsCount", 0L);
                long cmdsAfterEdit = GetLong(state, "cmdsAfterEditCount", 0L);
                long errs = GetLong(state, "consecutiveErrors", 0L);
                long toolMs = GetLong(state, "toolTotalMs", 0L);

                // 1. Read-only verification / smoke-test check (0 code edits, quick shell checks, 0 errors): ~55-70s quick_make tier
                bool heavyLongSuite = ContainsAnyPrompt(promptLow, "压测", "长时间", "重构", "升级", "热更新", "编译并推送");
                if (edits == 0L && workCalls <= 5L && toolMs < 25000L && errs == 0L && !heavyLongSuite)
                {
                    return "quick_make";
                }

                // 2. Single-artifact creation (1 doc/SVG/CAD part/file, <=1 follow-up command, <=6 domain work calls, 0 errors): ~55-85s quick_make tier
                bool heavyEngineering = ContainsAnyPrompt(promptLow, "压测", "重构", "升级", "推送", "部署", "发布", "多轮", "热更新");
                if (!heavyEngineering && edits <= 1L && cmdsAfterEdit <= 1L && workCalls <= 6L && errs == 0L)
                {
                    return "quick_make";
                }
                return "code_build";
            }
            return "inspect_audit";
        }

        private static string DetectEffectiveArchetype(Dictionary<string, object> state)
        {
            string promptArch = DetectPromptArchetype(GetStr(state, "lastUserInput", ""));
            string skillWf = GetStr(state, "detectedSkillWorkflow", "");
            if (skillWf == "generative_visual")
            {
                return "generative_visual";
            }
            if (skillWf == "deep_engineering" && GetArchetypeRank(promptArch) < 3)
            {
                promptArch = "code_build";
            }
            else if (skillWf == "cad_cae" && GetArchetypeRank(promptArch) < 2)
            {
                promptArch = "quick_make";
            }

            long workCalls = state.ContainsKey("workToolCount")
                ? GetLong(state, "workToolCount", 0L)
                : GetLong(state, "toolCallCount", 0L);
            if (workCalls > 0L)
            {
                string actualArch = DetectActualArchetype(state);
                // NEVER allow preliminary read_file calls (inspect_audit, rank 1) to demote a higher-rank creation/coding intent!
                if (GetArchetypeRank(actualArch) >= GetArchetypeRank(promptArch))
                {
                    return actualArch;
                }
                return promptArch;
            }
            return promptArch;
        }

        private static double GetArchetypeDefaultSec(string archetype, string modelName)
        {
            string m = (modelName ?? "").ToLowerInvariant();
            bool isHigh = m.Contains("high") || m.Contains("xhigh");
            double mult = 1.0;
            if (m.Contains("flash-lite") || m.Contains("flash_lite")) mult = 0.35;
            else if (m.Contains("flash")) mult = 0.52;
            else if (isHigh) mult = 1.0;
            else mult = 0.80;

            // Physical single-turn LLM floor: High reasoning models take ~48-54s even on a 1-turn Q&A reply!
            if (archetype == "short_qa") return isHigh ? 48.0 : Math.Max(12.0, Math.Round(24.0 * mult));
            if (archetype == "qa_plan") return Math.Max(16.0, Math.Round(54.0 * mult));
            if (archetype == "inspect_audit") return Math.Max(26.0, Math.Round(74.0 * mult));
            if (archetype == "quick_make") return Math.Max(28.0, Math.Round(74.0 * mult));
            if (archetype == "generative_visual") return Math.Max(55.0, Math.Round(148.0 * mult));
            if (archetype == "remote_sys_ops") return Math.Max(95.0, Math.Round(265.0 * mult));
            return Math.Max(55.0, Math.Round(176.0 * mult));
        }

        private static ArrayList BuildAutoMissionStages(Dictionary<string, object> state, string inferredPhase, double expectedTurnSec, string missionStatus)
        {
            string archetype = DetectEffectiveArchetype(state);
            long llmMs = GetLong(state, "llmTotalMs", 0L);
            long planPhaseLlm = GetLong(state, "llmPhasePlanMs", 0L);
            long genPhaseLlm = GetLong(state, "llmPhaseGenMs", 0L);
            long wrapPhaseLlm = GetLong(state, "llmPhaseWrapMs", 0L);
            if ((planPhaseLlm + genPhaseLlm + wrapPhaseLlm) == 0L && llmMs > 0L)
            {
                planPhaseLlm = llmMs;
            }

            var bd = GetDict(state, "pluginBreakdownMs");
            long coreMs = GetLong(bd, "Core Tools", 0L);
            long cmdMs = GetLong(bd, "Shell & Commands", 0L);
            long pluginMs = 0L;
            if (bd != null)
            {
                foreach (var kv in bd)
                {
                    if (kv.Key.StartsWith("Plugin:") || kv.Key.StartsWith("Subagents"))
                        pluginMs += GetLong(bd, kv.Key, 0L);
                }
            }

            bool isDone = missionStatus == "completed";
            long workCalls = state.ContainsKey("workToolCount") ? GetLong(state, "workToolCount", 0L) : GetLong(state, "toolCallCount", 0L);
            long edits = GetLong(state, "editsCount", 0L);
            bool inPostToolLlm = workCalls > 0L && GetLong(state, "currentToolStartMs", 0L) == 0L && GetLong(state, "currentInvocationStartMs", 0L) > 0L;
            var stages = new ArrayList();

            // 1. Pure Planning / Q&A Archetype (0 domain tools): 2 real stages -> 2/2 Done
            if ((archetype == "qa_plan" || archetype == "short_qa") && workCalls == 0L)
            {
                long thinkMs = isDone ? (long)(llmMs * 0.78) : llmMs;
                long replyMs = isDone ? Math.Max(1000L, llmMs - thinkMs) : 0L;
                stages.Add(MakeAutoStage("1. 问题解析与内部思考规划", "调研探索", isDone ? "done" : "in_progress", thinkMs, 0L, 0L, 0L, (int)Math.Max(6, Math.Round(expectedTurnSec * 0.75))));
                stages.Add(MakeAutoStage("2. 方案组织与回复输出", "通用执行", isDone ? "done" : "pending", replyMs, 0L, 0L, 0L, (int)Math.Max(4, Math.Round(expectedTurnSec * 0.25))));
                return stages;
            }

            // 2. Generative UI / Interactive SVG & Visual Creation Archetype: 3 domain-accurate stages
            if (archetype == "generative_visual")
            {
                bool specLoaded = workCalls > 0L || edits > 0L || isDone;
                bool widgetWritten = edits > 0L || isDone;
                // Once read_file(SKILL.md) finishes (or immediately if generating without read_file after initial turn), Stage 2 owns all generation thinking!
                string s1St = (specLoaded || isDone) ? "done" : "in_progress";
                string s2St = widgetWritten ? "done" : (specLoaded ? "in_progress" : "pending");
                string s3St = isDone ? "done" : (edits > 0L ? "in_progress" : "pending");

                long s1Core = edits > 0L ? Math.Min(coreMs, 250L) : coreMs;
                long s2Core = edits > 0L ? Math.Max(0L, coreMs - s1Core) : 0L;
                long s2Llm = genPhaseLlm + (!specLoaded ? 0L : 0L);
                long s3Llm = isDone && wrapPhaseLlm == 0L ? Math.Min(4000L, Math.Max(1000L, llmMs / 10)) : wrapPhaseLlm;
                if (isDone && s2Llm == 0L && llmMs > planPhaseLlm) s2Llm = Math.Max(0L, llmMs - planPhaseLlm - s3Llm);

                stages.Add(MakeAutoStage("1. 需求解析与 UI/绘图规范加载", "调研探索", s1St, planPhaseLlm, s1Core, 0L, pluginMs, (int)Math.Max(10, Math.Round(expectedTurnSec * 0.12))));
                stages.Add(MakeAutoStage("2. 交互组件与矢量图形代码生成", "编码实现", s2St, s2Llm, s2Core, cmdMs, 0L, (int)Math.Max(45, Math.Round(expectedTurnSec * 0.74))));
                stages.Add(MakeAutoStage("3. 组件落盘校验与内联渲染输出", "通用执行", s3St, s3Llm, 0L, 0L, 0L, (int)Math.Max(12, Math.Round(expectedTurnSec * 0.14))));
                return stages;
            }

            // 2.5 Remote SSH / Device / Network Troubleshooting & Archaeology Archetype: 4 operational stages (0 lost LLM time!)
            if (archetype == "remote_sys_ops")
            {
                bool connectedOrProbed = cmdMs > 0L || workCalls >= 2L || isDone;
                bool deepSearching = workCalls >= 3L || isDone;
                string r1St = (workCalls > 0L || isDone) ? "done" : "in_progress";
                string r2St = deepSearching ? "done" : (workCalls > 0L ? "in_progress" : "pending");
                string r3St = isDone ? "done" : (deepSearching ? "in_progress" : "pending");
                string r4St = isDone ? "done" : "pending";

                long r1Llm = planPhaseLlm > 0L ? planPhaseLlm : Math.Min(llmMs, Math.Max(4000L, llmMs / 5));
                long remLlm = Math.Max(0L, llmMs - r1Llm);
                long r4Llm = isDone ? Math.Min(25000L, Math.Max(2000L, remLlm / 5)) : 0L;
                long r3Llm = deepSearching ? Math.Max(0L, remLlm - r4Llm) : 0L;
                long r2Llm = (!deepSearching && workCalls > 0L) ? remLlm : 0L;
                long r2Cmd = deepSearching ? Math.Min(cmdMs, 3500L) : cmdMs;
                long r3Cmd = deepSearching ? Math.Max(0L, cmdMs - r2Cmd) : 0L;

                stages.Add(MakeAutoStage("1. 需求解析与检索/排障方案准备", "调研探索", r1St, r1Llm, 0L, 0L, 0L, (int)Math.Max(15, Math.Round(expectedTurnSec * 0.18))));
                stages.Add(MakeAutoStage("2. 远程主机/系统环境连接探测", "调研探索", r2St, r2Llm, Math.Min(coreMs, 400L), r2Cmd, pluginMs, (int)Math.Max(20, Math.Round(expectedTurnSec * 0.16))));
                stages.Add(MakeAutoStage("3. 深度目录扫描与命令排查核验", "构建测试", r3St, r3Llm, Math.Max(0L, coreMs - Math.Min(coreMs, 400L)), r3Cmd, 0L, (int)Math.Max(45, Math.Round(expectedTurnSec * 0.50))));
                stages.Add(MakeAutoStage("4. 排查结果核对与结论汇总输出", "通用执行", r4St, r4Llm, 0L, 0L, 0L, (int)Math.Max(15, Math.Round(expectedTurnSec * 0.16))));
                return stages;
            }

            // 3. Read-Only Inspection Archetype: advance to Stage 3 during post-read synthesis thinking, zero ghost time on pending!
            if (archetype == "inspect_audit")
            {
                bool hasTools = (coreMs + pluginMs) > 0L || workCalls > 0L;
                bool synthesizing = isDone || (hasTools && inPostToolLlm);
                string s1St = (hasTools || isDone) ? "done" : "in_progress";
                string s2St = synthesizing ? "done" : (hasTools ? "in_progress" : "pending");
                string s3St = isDone ? "done" : (synthesizing ? "in_progress" : "pending");

                long s1Llm = planPhaseLlm > 0L ? planPhaseLlm : Math.Min(llmMs, 6000L);
                long s3Llm = Math.Max(0L, llmMs - s1Llm);
                stages.Add(MakeAutoStage("1. 检索意图与问题分析", "调研探索", s1St, s1Llm, 0L, 0L, 0L, (int)Math.Max(8, Math.Round(expectedTurnSec * 0.25))));
                stages.Add(MakeAutoStage("2. 上下文读取与信息核对", "调研探索", s2St, 0L, coreMs, cmdMs, pluginMs, (int)Math.Max(6, Math.Round(expectedTurnSec * 0.25))));
                stages.Add(MakeAutoStage("3. 深度分析与结论回复输出", "通用执行", s3St, s3Llm, 0L, 0L, 0L, (int)Math.Max(10, Math.Round(expectedTurnSec * 0.50))));
                return stages;
            }

            // 4. Full Code / Build / Quick-Make Execution Archetype
            var recent = state.ContainsKey("recentTools") ? state["recentTools"] as ArrayList : null;
            bool hasRead = false, hasEdit = edits > 0L, hasCmd = false;
            if (recent != null)
            {
                foreach (object r in recent)
                {
                    string rt = Convert.ToString(r);
                    if (rt == "read_file" || rt == "search_web") hasRead = true;
                    else if (rt == "edit_file" || rt == "write_file") hasEdit = true;
                    else if (rt == "run_command" || rt.StartsWith("mcp_")) hasCmd = true;
                }
            }
            // Key causal fix: once read_file completes and the next LLM invocation begins (inPostToolLlm), advance activeIdx from 1 (Read) to 2 (Code/Artifact Generation)!
            int activeIdx = isDone ? 4 : ((hasCmd || hasEdit || (hasRead && inPostToolLlm)) ? 2 : (hasRead ? 1 : 0));
            if (hasEdit && !hasCmd && inPostToolLlm && edits >= 1L && archetype == "quick_make")
            {
                activeIdx = 3;
            }
            long sPlanLlm = planPhaseLlm > 0L ? planPhaseLlm : ((hasRead || hasEdit || hasCmd) ? Math.Min(llmMs, Math.Max(3000L, llmMs / 4)) : llmMs);
            long nonPlanLlm = Math.Max(0L, llmMs - sPlanLlm);
            // Keep 100% of non-plan LLM thinking visible on Stage 3 while Stage 4 is still pending (never hide wrapPhaseLlm inside a zeroed pending Stage 4!)
            long sWrapLlm = (isDone || activeIdx >= 3)
                ? (wrapPhaseLlm > 0L ? Math.Min(nonPlanLlm, wrapPhaseLlm) : Math.Max(1000L, nonPlanLlm / 4))
                : 0L;
            long sExecLlm = Math.Max(0L, nonPlanLlm - sWrapLlm);

            stages.Add(MakeAutoStage("1. 需求理解与方案规划", "调研探索", activeIdx > 0 || isDone ? "done" : "in_progress", sPlanLlm, 0L, 0L, 0L, (int)Math.Max(10, Math.Round(expectedTurnSec * 0.22))));
            if (hasRead || !isDone)
            {
                stages.Add(MakeAutoStage("2. 上下文检索与规范分析", "调研探索", (isDone || activeIdx > 1) ? "done" : (activeIdx == 1 ? "in_progress" : "pending"), 0L, hasEdit ? Math.Min(coreMs, 400L) : coreMs, 0L, pluginMs, (int)Math.Max(6, Math.Round(expectedTurnSec * 0.14))));
            }
            long editCoreMs = hasEdit ? Math.Max(0L, coreMs - Math.Min(coreMs, 400L)) : 0L;
            stages.Add(MakeAutoStage(hasRead || !isDone ? "3. 方案实现与代码/产物生成" : "2. 方案实现与代码/产物生成", hasEdit ? "编码实现" : "构建测试", (isDone || activeIdx > 2) ? "done" : (activeIdx == 2 ? "in_progress" : "pending"), sExecLlm, editCoreMs, cmdMs, 0L, (int)Math.Max(16, Math.Round(expectedTurnSec * 0.46))));
            stages.Add(MakeAutoStage(hasRead || !isDone ? "4. 结果校验与回复生成" : "3. 结果校验与回复生成", "通用执行", isDone ? "done" : (activeIdx == 3 ? "in_progress" : "pending"), sWrapLlm, 0L, 0L, 0L, (int)Math.Max(8, Math.Round(expectedTurnSec * 0.18))));
            return stages;
        }

        private static Dictionary<string, object> MakeAutoStage(string title, string catLabel, string status, long llmMs, long coreMs, long cmdMs, long pluginMs, int expectedSec)
        {
            // Strict causal invariant: pending / skipped stages MUST NEVER show non-zero ghost durations!
            if (status == "pending" || status == "skipped")
            {
                llmMs = 0L;
                coreMs = 0L;
                cmdMs = 0L;
                pluginMs = 0L;
            }
            long sumMs = llmMs + coreMs + cmdMs + pluginMs;
            string sub = status == "done" ? "已完成" : (status == "skipped" ? "无需执行" : (status == "in_progress" ? "当前任务阶段执行中" : "待执行"));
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

        private static string InferTrajectoryPhase(Dictionary<string, object> state)
        {
            string arch = GetStr(state, "taskArchetype", "");
            long edits = GetLong(state, "editsCount", 0L);
            long workCalls = state.ContainsKey("workToolCount") ? GetLong(state, "workToolCount", 0L) : GetLong(state, "toolCallCount", 0L);
            bool inLlm = GetLong(state, "currentToolStartMs", 0L) == 0L && GetLong(state, "currentInvocationStartMs", 0L) > 0L;

            if (arch == "remote_sys_ops")
            {
                return workCalls >= 2L ? "远程连接与深度排查期" : "排障方案准备与连接探测期";
            }
            if (arch == "generative_visual")
            {
                if (edits > 0L) return "组件校验与内联渲染期";
                if (workCalls > 0L || inLlm) return "交互组件与矢量代码生成期";
            }
            var recent = state.ContainsKey("recentTools") ? state["recentTools"] as ArrayList : null;
            if (recent == null || recent.Count == 0) return "规划与推理期";
            string last = Convert.ToString(recent[recent.Count - 1]);
            if (last == "run_command" || last.Contains("test") || last.Contains("fea")) return "构建与验证期";
            if (last == "write_file" || last == "edit_file") return inLlm ? "结果复核与回复生成期" : "代码编写与修改期";
            if (last.StartsWith("mcp_")) return "插件协同执行期";
            if (inLlm && workCalls > 0L)
            {
                return arch == "inspect_audit" ? "深度分析与结论汇总期" : "方案构思与代码生成期";
            }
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
            if (totalSec < 3600)
            {
                int m = totalSec / 60;
                int s = totalSec % 60;
                return s > 0 ? string.Format("{0}m {1}s", m, s) : string.Format("{0}m", m);
            }
            int h = totalSec / 3600;
            int remM = (totalSec % 3600) / 60;
            return remM > 0 ? string.Format("{0}h {1}m", h, remM) : string.Format("{0}h", h);
        }

        private static string TranslateConfidence(string c)
        {
            if (c == "high") return "高";
            if (c == "low") return "低";
            return "中";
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

        private static void MarkActiveStepStopped(Dictionary<string, object> state, string label)
        {
            var steps = state.ContainsKey("steps") ? state["steps"] as ArrayList : null;
            if (steps == null) return;
            foreach (object item in steps)
            {
                var s = item as Dictionary<string, object>;
                if (s != null && GetStr(s, "status", "") == "in_progress")
                {
                    s["currentSubPhase"] = label;
                }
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

        private static Dictionary<string, object> CreateInitialState(string convId, string modelName, long nowMs, string lastUserInput)
        {
            int targetSec = ParseExplicitTargetSeconds(lastUserInput);
            return new Dictionary<string, object>
            {
                { "conversationId", convId },
                { "modelName", modelName },
                { "startedAtMs", nowMs },
                { "missionStartedAtMs", nowMs },
                { "turnStartedAtMs", nowMs },
                { "updatedAtMs", nowMs },
                { "activeElapsedMs", 0L },
                { "agentActiveMs", 0L },
                { "backgroundElapsedMs", 0L },
                { "backgroundActive", false },
                { "status", "running" },
                { "currentActivity", "初始化任务" },
                { "invocationCount", 0L },
                { "toolCallCount", 0L },
                { "llmTotalMs", 0L },
                { "toolTotalMs", 0L },
                { "errorCount", 0L },
                { "consecutiveErrors", 0L },
                { "explicitTargetSec", (long)targetSec },
                { "explicitTargetSource", targetSec > 0 ? "user_prompt" : "" },
                { "initialTotalMinSec", 0L },
                { "initialTotalMaxSec", 0L },
                { "baselineRank", 0L },
                { "baselineSource", "" },
                { "lastUserInput", lastUserInput ?? "" },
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
            if (IsZeroCostMetaTool(toolName)) return;
            var arr = state.ContainsKey("recentTools") ? state["recentTools"] as ArrayList : null;
            if (arr == null) arr = new ArrayList();
            arr.Add(toolName);
            while (arr.Count > 8) arr.RemoveAt(0);
            state["recentTools"] = arr;
        }

        private static void UpdateEwmaAnchored(Dictionary<string, object> ewma, string key, double sampleSec, double defaultPrior)
        {
            if (sampleSec <= 0.05 || sampleSec > 3600.0) return;
            double prev = ewma.ContainsKey(key) ? Convert.ToDouble(ewma[key]) : defaultPrior;
            // Winsorize extreme single-step outliers to [0.4x, 2.2x] of prior so 1 giant step doesn't blow up future predictions
            double clampedSample = Math.Max(prev * 0.40, Math.Min(prev * 2.20, sampleSec));
            double alpha = 0.30;
            ewma[key] = Math.Round(alpha * clampedSample + (1.0 - alpha) * prev, 3);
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

        private static void AppendAccuracyLedger(string historyDir, Dictionary<string, object> state, Dictionary<string, object> ewma, long actualTotalSec, long nowMs, JavaScriptSerializer serializer)
        {
            try
            {
                if (actualTotalSec < 3L) return;
                long initMin = GetLong(state, "initialTotalMinSec", 0L);
                long initMax = GetLong(state, "initialTotalMaxSec", 0L);
                if (initMin <= 0L && initMax <= 0L) return;
                double initMid = (initMin + initMax) / 2.0;
                double relErr = actualTotalSec > 0 ? Math.Abs(initMid - actualTotalSec) / (double)actualTotalSec : 0.12;
                double apePct = Math.Round(relErr * 100.0, 1);
                bool inRange = (actualTotalSec >= initMin && actualTotalSec <= initMax);

                // Self-tightening adaptive interval band: shrinks toward ±8-10% as local predictions prove accurate!
                string bSrc = GetStr(state, "baselineSource", "unstructured");
                string bandKey = bSrc == "steps" ? "err_band:steps" : "err_band:unstructured";
                double clampedBand = Math.Max(0.07, Math.Min(0.20, relErr));
                UpdateEwmaAnchored(ewma, bandKey, clampedBand, 0.12);

                string rawPrompt = GetStr(state, "lastUserInput", "").Replace("\r", " ").Replace("\n", " ").Trim();
                if (rawPrompt.Length > 28) rawPrompt = rawPrompt.Substring(0, 28) + "…";
                if (string.IsNullOrEmpty(rawPrompt))
                {
                    var steps = state.ContainsKey("steps") ? state["steps"] as ArrayList : null;
                    if (steps != null && steps.Count > 0)
                    {
                        var s0 = steps[0] as Dictionary<string, object>;
                        if (s0 != null) rawPrompt = GetStr(s0, "title", "");
                    }
                }
                double maxDur = Math.Max(1.0, Math.Max(initMid, (double)actualTotalSec));
                double minDur = Math.Max(0.0, Math.Min(initMid, (double)actualTotalSec));
                double accuracyPct = Math.Round((minDur / maxDur) * 100.0, 1);

                var entry = new Dictionary<string, object>
                {
                    { "timestampMs", nowMs },
                    { "conversationId", GetStr(state, "conversationId", "") },
                    { "taskTitle", rawPrompt },
                    { "modelName", GetStr(state, "modelName", "") },
                    { "baselineSource", GetStr(state, "baselineSource", "") },
                    { "actualTotalSec", actualTotalSec },
                    { "initialTotalMinSec", initMin },
                    { "initialTotalMaxSec", initMax },
                    { "initialMidSec", Math.Round(initMid, 1) },
                    { "withinBaselineRange", inRange },
                    { "midApePercent", apePct },
                    { "accuracyPct", accuracyPct },
                    { "llmSec", Math.Round(GetLong(state, "llmTotalMs", 0L) / 1000.0, 1) },
                    { "toolSec", Math.Round(GetLong(state, "toolTotalMs", 0L) / 1000.0, 1) }
                };
                string ledgerPath = Path.Combine(historyDir, "accuracy_log.jsonl");
                File.AppendAllText(ledgerPath, serializer.Serialize(entry) + "\n", new UTF8Encoding(false));
            }
            catch { }
        }

        private static long ClampToolOrLlmDuration(long durMs)
        {
            if (durMs < 0L) return 0L;
            if (durMs > BackgroundGapCapMs) return BackgroundGapCapMs;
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

        private static double GetDouble(Dictionary<string, object> d, string key, double def)
        {
            if (d != null && d.ContainsKey(key) && d[key] != null)
            {
                try { return Convert.ToDouble(d[key]); } catch { }
            }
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
            if (d != null && d.ContainsKey(key))
                return d[key] as Dictionary<string, object>;
            return null;
        }
    }
}
