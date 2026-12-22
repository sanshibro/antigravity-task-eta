using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

namespace AntigravityTaskEta
{
    // Task ETA 2.0 Single-Source-of-Truth MCP Server & MCP App Host
    // Collector records pure facts -> Server computes Conditional Survival Quantiles (P10/P50/P90) & Option A Time Ratio -> UI renders purely!
    public static class EtaMcpServer
    {
        private const string AppUri = "ui://task-eta/app.html";
        private static long MonotonicSeq = 0L;

        private static long NextServerSeq()
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (now <= MonotonicSeq) MonotonicSeq++;
            else MonotonicSeq = now;
            return MonotonicSeq;
        }

        public static int Main(string[] args)
        {
            Console.InputEncoding = Encoding.UTF8;
            Console.OutputEncoding = new UTF8Encoding(false);

            string baseDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\', '/');
            string defaultRoot = Directory.Exists(Path.Combine(baseDir, "src"))
                ? baseDir
                : (Directory.GetParent(baseDir) != null ? Directory.GetParent(baseDir).FullName : baseDir);

            string pluginRoot = Environment.GetEnvironmentVariable("PLUGIN_ROOT");
            if (string.IsNullOrWhiteSpace(pluginRoot) || pluginRoot.Contains("${"))
                pluginRoot = defaultRoot;

            string dataDir = Environment.GetEnvironmentVariable("PLUGIN_DATA");
            if (dataDir != null && dataDir.Contains("${"))
                dataDir = "";

            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--plugin-root" && i + 1 < args.Length)
                {
                    string val = args[++i];
                    if (!string.IsNullOrWhiteSpace(val) && !val.Contains("${")) pluginRoot = val;
                }
                else if (args[i] == "--data-dir" && i + 1 < args.Length)
                {
                    string val = args[++i];
                    if (!string.IsNullOrWhiteSpace(val) && !val.Contains("${")) dataDir = val;
                }
            }

            if (string.IsNullOrWhiteSpace(dataDir))
            {
                string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                string agyPluginData = Path.Combine(userProfile, ".gemini", "antigravity", "plugin_data", "task-eta");
                if (Directory.Exists(agyPluginData))
                    dataDir = agyPluginData;
                else
                    dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "antigravity-task-eta");
            }

            var serializer = new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024 };
            using (var reader = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    Dictionary<string, object> req;
                    try { req = serializer.Deserialize<Dictionary<string, object>>(line); }
                    catch { continue; }
                    if (req == null || !req.ContainsKey("id")) continue;

                    string method = req.ContainsKey("method") && req["method"] != null ? Convert.ToString(req["method"]) : "";
                    object id = req["id"];
                    var reqParams = req.ContainsKey("params") ? req["params"] as Dictionary<string, object> : null;

                    try
                    {
                        object result = HandleMethod(method, reqParams, pluginRoot, dataDir, serializer);
                        WriteResponse(id, result, null, serializer);
                    }
                    catch (Exception ex)
                    {
                        WriteResponse(id, null, new Dictionary<string, object>
                        {
                            { "code", -32601 },
                            { "message", ex.Message }
                        }, serializer);
                    }
                }
            }
            return 0;
        }

        private static object HandleMethod(string method, Dictionary<string, object> reqParams, string pluginRoot, string dataDir, JavaScriptSerializer serializer)
        {
            if (method == "initialize")
            {
                return new Dictionary<string, object>
                {
                    { "protocolVersion", "2025-03-26" },
                    {
                        "capabilities", new Dictionary<string, object>
                        {
                            { "tools", new Dictionary<string, object>() },
                            { "resources", new Dictionary<string, object>() }
                        }
                    },
                    {
                        "serverInfo", new Dictionary<string, object>
                        {
                            { "name", "antigravity-task-eta" },
                            { "version", AtomicFileStore.EngineVersion }
                        }
                    }
                };
            }
            if (method == "ping" || method == "logging/setLevel")
                return new Dictionary<string, object>();
            if (method == "prompts/list")
                return new Dictionary<string, object> { { "prompts", new object[0] } };
            if (method == "resources/templates/list")
                return new Dictionary<string, object> { { "resourceTemplates", new object[0] } };
            if (method == "resources/list")
            {
                return new Dictionary<string, object>
                {
                    {
                        "resources", new object[]
                        {
                            new Dictionary<string, object>
                            {
                                { "uri", AppUri },
                                { "name", "Task ETA 2.0 Progress Bar Dashboard" },
                                { "mimeType", "text/html;profile=mcp-app" },
                                {
                                    "_meta", new Dictionary<string, object>
                                    {
                                        { "ui", new Dictionary<string, object> { { "prefersBorder", false } } },
                                        { "com.google.antigravity/ui", new Dictionary<string, object> { { "scrollable", false } } }
                                    }
                                }
                            }
                        }
                    }
                };
            }
            if (method == "resources/read")
            {
                string htmlPath = Path.Combine(pluginRoot, "src", "ui", "app.html");
                string html = File.Exists(htmlPath)
                    ? File.ReadAllText(htmlPath, Encoding.UTF8)
                    : "<html><body>Task ETA UI file not found.</body></html>";
                return new Dictionary<string, object>
                {
                    {
                        "contents", new object[]
                        {
                            new Dictionary<string, object>
                            {
                                { "uri", AppUri },
                                { "mimeType", "text/html;profile=mcp-app" },
                                { "text", html }
                            }
                        }
                    }
                };
            }
            if (method == "tools/list")
            {
                return new Dictionary<string, object>
                {
                    {
                        "tools", new object[]
                        {
                            new Dictionary<string, object>
                            {
                                { "name", "open_task_eta" },
                                { "title", "Task ETA Progress Bar" },
                                { "description", "Opens the Task ETA 2.0 Progress Bar widget showing live Option A time-ratio percentage, conditional survival remaining time (P50 & P10-P90), concurrent tasks, and stage breakdown." },
                                {
                                    "inputSchema", new Dictionary<string, object>
                                    {
                                        { "type", "object" },
                                        {
                                            "properties", new Dictionary<string, object>
                                            {
                                                { "conversationId", new Dictionary<string, object> { { "type", "string" } } }
                                            }
                                        }
                                    }
                                },
                                {
                                    "_meta", new Dictionary<string, object>
                                    {
                                        { "ui", new Dictionary<string, object> { { "resourceUri", AppUri }, { "visibility", new[] { "model", "app" } } } },
                                        {
                                            "com.google.antigravity/ui", new Dictionary<string, object>
                                            {
                                                {
                                                    "entrypoints", new object[]
                                                    {
                                                        new Dictionary<string, object> { { "type", "aux_pane" }, { "title", "Task ETA" } },
                                                        new Dictionary<string, object> { { "type", "global" }, { "title", "Task ETA" } }
                                                    }
                                                }
                                            }
                                        }
                                    }
                                }
                            },
                            new Dictionary<string, object>
                            {
                                { "name", "eta_get_live_state" },
                                { "title", "Get Live Task ETA State" },
                                { "description", "Returns unified server-computed live task progress, conditional survival P50/P10-P90 remaining time, and concurrent task states." },
                                {
                                    "inputSchema", new Dictionary<string, object>
                                    {
                                        { "type", "object" },
                                        {
                                            "properties", new Dictionary<string, object>
                                            {
                                                { "conversationId", new Dictionary<string, object> { { "type", "string" } } },
                                                { "clientUiVersion", new Dictionary<string, object> { { "type", "string" } } }
                                            }
                                        }
                                    }
                                },
                                {
                                    "_meta", new Dictionary<string, object>
                                    {
                                        { "ui", new Dictionary<string, object> { { "visibility", new[] { "model", "app" } } } }
                                    }
                                }
                            },
                            new Dictionary<string, object>
                            {
                                { "name", "eta_report_progress" },
                                { "title", "Report External Sub-Step Progress" },
                                { "description", "External interoperability endpoint allowing deterministic external batch scripts or partner plugins to report sub-step progress (0-100%)." },
                                {
                                    "inputSchema", new Dictionary<string, object>
                                    {
                                        { "type", "object" },
                                        {
                                            "properties", new Dictionary<string, object>
                                            {
                                                { "conversationId", new Dictionary<string, object> { { "type", "string" } } },
                                                { "percent", new Dictionary<string, object> { { "type", "integer" }, { "minimum", 0 }, { "maximum", 100 } } },
                                                { "label", new Dictionary<string, object> { { "type", "string" } } }
                                            }
                                        },
                                        { "required", new[] { "percent", "label" } }
                                    }
                                }
                            }
                        }
                    }
                };
            }
            if (method == "tools/call")
            {
                string toolName = reqParams != null && reqParams.ContainsKey("name") ? Convert.ToString(reqParams["name"]) : "";
                var toolArgs = reqParams != null && reqParams.ContainsKey("arguments") ? reqParams["arguments"] as Dictionary<string, object> : new Dictionary<string, object>();

                if (toolName == "open_task_eta" || toolName == "eta_get_live_state")
                {
                    string convId = toolArgs != null && toolArgs.ContainsKey("conversationId") ? Convert.ToString(toolArgs["conversationId"]) : "";
                    string clientUiVer = toolArgs != null && toolArgs.ContainsKey("clientUiVersion") ? Convert.ToString(toolArgs["clientUiVersion"]) : "";

                    var corpus = SurvivalEtaEngine.LoadCorpusCached(dataDir, serializer);
                    int activeTaskCount;
                    Dictionary<string, List<int>> childRemByRoot;
                    ArrayList concurrentTasks = BuildConcurrentTasksOverview(dataDir, corpus, serializer, out activeTaskCount, out childRemByRoot);
                    var state = LoadAndComputeLiveState(dataDir, convId, concurrentTasks, corpus, childRemByRoot, serializer);

                    state["_serverSeq"] = NextServerSeq();
                    state["_engineVersion"] = AtomicFileStore.EngineVersion;
                    state["_concurrentTasks"] = concurrentTasks;
                    state["_activeTaskCount"] = activeTaskCount;
                    state["_accuracyLedger"] = LoadAccuracyAndCheckpointLedger(dataDir, serializer);
                    state["_mlSummary"] = LoadCorpusSummary(dataDir, corpus, serializer);

                    string htmlPath = Path.Combine(pluginRoot, "src", "ui", "app.html");
                    if (File.Exists(htmlPath))
                    {
                        string diskUiVer = File.GetLastWriteTimeUtc(htmlPath).Ticks.ToString();
                        state["_uiVersion"] = diskUiVer;
                        if (!string.IsNullOrEmpty(clientUiVer) && clientUiVer != diskUiVer)
                        {
                            state["_hotReloadHtml"] = File.ReadAllText(htmlPath, Encoding.UTF8);
                        }
                    }

                    var eta = state.ContainsKey("eta") ? state["eta"] as Dictionary<string, object> : null;
                    int pct = SurvivalEtaEngine.GetInt(eta, "progressPercent", 0);
                    string bar = SurvivalEtaEngine.GetStr(eta, "progressBar", "░░░░░░░░░░░░░░░░");
                    int elapSec = SurvivalEtaEngine.GetInt(eta, "elapsedSec", 0);
                    int remPt = SurvivalEtaEngine.GetInt(eta, "etaPointSec", 0);
                    int minSec = SurvivalEtaEngine.GetInt(eta, "etaMinSec", 0);
                    int maxSec = SurvivalEtaEngine.GetInt(eta, "etaMaxSec", 0);
                    string summary = string.Format(
                        "Task ETA 2.0: [{0}] {1}% | Active: {2} | Elapsed: {3}s | Remaining P50: ~{4}s (P10-P90: {5}s-{6}s)",
                        bar, pct, activeTaskCount, elapSec, remPt, minSec, maxSec);

                    return new Dictionary<string, object>
                    {
                        { "content", new object[] { new Dictionary<string, object> { { "type", "text" }, { "text", summary } } } },
                        { "structuredContent", state }
                    };
                }
                if (toolName == "eta_report_progress")
                {
                    string convId = ResolveActiveConversationId(dataDir, toolArgs != null && toolArgs.ContainsKey("conversationId") ? Convert.ToString(toolArgs["conversationId"]) : "", serializer);
                    int pct = toolArgs != null && toolArgs.ContainsKey("percent") ? Convert.ToInt32(toolArgs["percent"]) : 50;
                    string label = toolArgs != null && toolArgs.ContainsKey("label") ? Convert.ToString(toolArgs["label"]) : "External progress";

                    string extDir = Path.Combine(dataDir, "external_progress");
                    Directory.CreateDirectory(extDir);
                    var extObj = new Dictionary<string, object>
                    {
                        { "percent", Math.Max(0, Math.Min(100, pct)) },
                        { "label", label },
                        { "updatedAtMs", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() }
                    };
                    AtomicFileStore.WriteJsonAtomic(Path.Combine(extDir, convId + ".json"), extObj, serializer);

                    return new Dictionary<string, object>
                    {
                        { "content", new object[] { new Dictionary<string, object> { { "type", "text" }, { "text", "Updated external sub-step progress to " + pct + "% (" + label + ")." } } } }
                    };
                }
            }

            throw new Exception("Method not found: " + method);
        }

        private static string ResolveActiveConversationId(string dataDir, string requestedId, JavaScriptSerializer serializer)
        {
            if (!string.IsNullOrWhiteSpace(requestedId)) return requestedId;
            string latestPath = Path.Combine(dataDir, "state", "_latest.json");
            var d = AtomicFileStore.ReadJsonSafe(latestPath, serializer);
            string cid = SurvivalEtaEngine.GetStr(d, "latestConversationId", "");
            return !string.IsNullOrEmpty(cid) ? cid : "default";
        }

        private static bool IsActiveStatus(string status)
        {
            return status == "running" || status == "retrying" || status == "background_running" || status == "waiting_user";
        }

        // Generation-aware external cancel check: NEVER cancels a restarted generation using an older CANCELED step!
        private static void DetectExternalCancelGenerationSafe(Dictionary<string, object> state, string convId, string statePath, JavaScriptSerializer serializer)
        {
            string status = SurvivalEtaEngine.GetStr(state, "status", "");
            if (status != "running" && status != "retrying") return;

            long updatedAt = SurvivalEtaEngine.GetLong(state, "updatedAtMs", 0L);
            long missionStartMs = SurvivalEtaEngine.GetLong(state, "missionStartedAtMs", 0L);
            int missionStartStep = SurvivalEtaEngine.GetInt(state, "missionStartUserStepIndex", -1);
            if (updatedAt <= 0L) return;

            string tp = SurvivalEtaEngine.GetStr(state, "transcriptPath", "");
            if (string.IsNullOrEmpty(tp) || !File.Exists(tp))
                tp = TranscriptTailReader.ResolveTranscriptPath(null, convId);

            var tel = TranscriptTailReader.InspectTail(tp, serializer);
            if (tel == null || !tel.LastStepIsCanceled) return;

            // Verify this CANCELED step belongs to the CURRENT mission generation!
            if (missionStartStep >= 0 && tel.LastStepIndex < missionStartStep) return;
            if (tel.LatestUserStepIndex > tel.LastStepIndex) return;
            if (missionStartMs > 0L && tel.LastStepCreatedAtMs > 0L && tel.LastStepCreatedAtMs < (missionStartMs - 2000L)) return;

            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            AtomicFileStore.WithFileLock(statePath, 2000, () =>
            {
                var fresh = AtomicFileStore.ReadJsonSafe(statePath, serializer);
                if (fresh.Count == 0) return;
                string freshSt = SurvivalEtaEngine.GetStr(fresh, "status", "");
                if (freshSt != "running" && freshSt != "retrying") return;
                if (SurvivalEtaEngine.GetLong(fresh, "missionGeneration", 1L) != SurvivalEtaEngine.GetLong(state, "missionGeneration", 1L))
                    return;

                long inFlightMs = Math.Max(0L, Math.Min(3600000L, nowMs - SurvivalEtaEngine.GetLong(fresh, "updatedAtMs", nowMs)));
                long frozenActiveMs = SurvivalEtaEngine.GetLong(fresh, "activeElapsedMs", 0L) + inFlightMs;
                var prevEta = fresh.ContainsKey("eta") ? fresh["eta"] as Dictionary<string, object> : null;
                int frozenPct = prevEta != null ? SurvivalEtaEngine.GetInt(prevEta, "progressPercent", 10) : 10;

                fresh["activeElapsedMs"] = frozenActiveMs;
                fresh["updatedAtMs"] = nowMs;
                fresh["status"] = "canceled";
                fresh["backgroundActive"] = false;
                fresh["currentInvocationStartMs"] = 0L;
                fresh["currentToolStartMs"] = 0L;
                fresh["frozenProgressPercent"] = frozenPct;
                fresh["currentActivity"] = "已停止 (检测到用户手动取消)";
                AtomicFileStore.WriteJsonAtomicUnlocked(statePath, fresh, serializer);

                foreach (var kv in fresh) state[kv.Key] = kv.Value;
            });
        }

        // Unified Single-Source-of-Truth Server Evaluation (replaces old InterpolateInFlightWallClock!)
        private static void ComputeUnifiedLiveEta(
            Dictionary<string, object> state,
            string statePath,
            List<Dictionary<string, object>> corpus,
            List<int> activeChildRemSecs,
            bool persistDueCheckpoints,
            JavaScriptSerializer serializer)
        {
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            string status = SurvivalEtaEngine.GetStr(state, "status", "completed");
            long updatedAt = SurvivalEtaEngine.GetLong(state, "updatedAtMs", nowMs);
            long baseActiveMs = SurvivalEtaEngine.GetLong(state, "activeElapsedMs", 0L);
            long liveActiveMs = baseActiveMs;

            long inFlightMs = (updatedAt > 0L && nowMs > updatedAt) ? Math.Min(14400000L, nowMs - updatedAt) : 0L;

            if (status == "running" || status == "retrying" || status == "background_running")
            {
                liveActiveMs = baseActiveMs + inFlightMs;
                state["activeElapsedMs"] = liveActiveMs;
                if (status == "background_running")
                    state["backgroundElapsedMs"] = SurvivalEtaEngine.GetLong(state, "backgroundElapsedMs", 0L) + inFlightMs;
                else
                    state["agentActiveMs"] = SurvivalEtaEngine.GetLong(state, "agentActiveMs", 0L) + inFlightMs;

                // Live-interpolate in-flight LLM or tool latency into telemetry & active step without mutating disk counters
                var bd = state.ContainsKey("pluginBreakdownMs") ? state["pluginBreakdownMs"] as Dictionary<string, object> : null;
                if (bd == null) { bd = new Dictionary<string, object>(); state["pluginBreakdownMs"] = bd; }

                long invStart = SurvivalEtaEngine.GetLong(state, "currentInvocationStartMs", 0L);
                long toolStart = SurvivalEtaEngine.GetLong(state, "currentToolStartMs", 0L);
                string curTool = SurvivalEtaEngine.GetStr(state, "currentToolName", "");
                string activeField = "llmMs";

                if (invStart > 0L && status != "background_running")
                {
                    bd["LLM Thinking"] = SurvivalEtaEngine.GetLong(bd, "LLM Thinking", 0L) + inFlightMs;
                    activeField = "llmMs";
                }
                else if (toolStart > 0L && status != "background_running")
                {
                    string bName = curTool == "run_command"
                        ? "Shell & Commands"
                        : (curTool.StartsWith("mcp_") ? ("Plugin: " + curTool.Substring(4).Split('_')[0]) : "Core Tools");
                    bd[bName] = SurvivalEtaEngine.GetLong(bd, bName, 0L) + inFlightMs;
                    activeField = curTool == "run_command" ? "cmdMs" : (curTool.StartsWith("mcp_") ? "pluginMs" : "coreToolMs");
                }

                if (SurvivalEtaEngine.HasExplicitSteps(state))
                {
                    var steps = state["steps"] as ArrayList;
                    if (steps != null)
                    {
                        foreach (object item in steps)
                        {
                            var stg = item as Dictionary<string, object>;
                            if (stg != null && SurvivalEtaEngine.GetStr(stg, "status", "") == "in_progress")
                            {
                                stg[activeField] = SurvivalEtaEngine.GetLong(stg, activeField, 0L) + inFlightMs;
                                break;
                            }
                        }
                    }
                }
            }
            else if (status == "waiting_user")
            {
                // Frozen active timer! Track ongoing human wait separately for display transparency.
                state["userWaitElapsedMs"] = SurvivalEtaEngine.GetLong(state, "userWaitElapsedMs", 0L) + inFlightMs;
            }

            long mStart = SurvivalEtaEngine.GetLong(state, "missionStartedAtMs", nowMs);
            if (mStart > 0L && nowMs >= mStart) state["wallClockMs"] = nowMs - mStart;

            bool isCompleted = status == "completed";

            // Persist any newly crossed 0/15/30/45/90s immutable checkpoint snapshot safely under lock!
            if (persistDueCheckpoints && !string.IsNullOrEmpty(statePath) && File.Exists(statePath))
            {
                var curFrozen = state.ContainsKey("frozenCheckpoints") ? state["frozenCheckpoints"] as Dictionary<string, object> : null;
                int liveSecCheck = (int)Math.Round(liveActiveMs / 1000.0);
                bool needsFreeze = false;
                for (int i = 0; i < SurvivalEtaEngine.StandardCheckpointsSec.Length; i++)
                {
                    int cp = SurvivalEtaEngine.StandardCheckpointsSec[i];
                    if (cp < liveSecCheck && (curFrozen == null || !curFrozen.ContainsKey("t" + cp)))
                    {
                        needsFreeze = true;
                        break;
                    }
                }
                if (needsFreeze)
                {
                    AtomicFileStore.WithFileLock(statePath, 1500, () =>
                    {
                        var diskState = AtomicFileStore.ReadJsonSafe(statePath, serializer);
                        if (diskState.Count > 0 && SurvivalEtaEngine.GetLong(diskState, "missionGeneration", 1L) == SurvivalEtaEngine.GetLong(state, "missionGeneration", 1L))
                        {
                            if (SurvivalEtaEngine.EnsureFrozenCheckpoints(diskState, corpus, liveActiveMs, isCompleted, nowMs))
                            {
                                AtomicFileStore.WriteJsonAtomicUnlocked(statePath, diskState, serializer);
                                state["frozenCheckpoints"] = diskState["frozenCheckpoints"];
                            }
                        }
                    });
                }
            }

            var snap = SurvivalEtaEngine.BuildLiveCausalSnapshot(state, liveActiveMs, nowMs);
            var pred = SurvivalEtaEngine.EvaluateCausalPrediction(snap, corpus, activeChildRemSecs);

            int totPt = SurvivalEtaEngine.GetInt(pred, "totalPointSec", 30);
            int initPt = SurvivalEtaEngine.GetInt(state, "initialTotalPointSec", totPt);
            int initMin = SurvivalEtaEngine.GetInt(state, "initialTotalMinSec", SurvivalEtaEngine.GetInt(pred, "totalMinSec", totPt));
            int initMax = SurvivalEtaEngine.GetInt(state, "initialTotalMaxSec", SurvivalEtaEngine.GetInt(pred, "totalMaxSec", totPt));

            pred["initialTotalPointSec"] = initPt > 0 ? initPt : totPt;
            pred["initialTotalMinSec"] = initMin > 0 ? initMin : totPt;
            pred["initialTotalMaxSec"] = initMax > 0 ? initMax : totPt;
            pred["baselineSource"] = SurvivalEtaEngine.GetStr(state, "baselineSource", SurvivalEtaEngine.GetStr(state, "promptIntent", "survival_t0"));
            pred["explicitTargetSec"] = SurvivalEtaEngine.GetInt(state, "explicitTargetSec", 0);
            pred["parallelChildCount"] = activeChildRemSecs != null ? activeChildRemSecs.Count : 0;

            if (SurvivalEtaEngine.HasExplicitSteps(state))
            {
                var steps = state["steps"] as ArrayList;
                int doneCnt = SurvivalEtaEngine.GetInt(snap, "doneSteps", 0);
                int totCnt = SurvivalEtaEngine.GetInt(snap, "totalSteps", steps != null ? steps.Count : 0);
                string activeTitle = "";
                if (steps != null)
                {
                    foreach (object item in steps)
                    {
                        var s = item as Dictionary<string, object>;
                        if (s != null && SurvivalEtaEngine.GetStr(s, "status", "") == "in_progress")
                        {
                            activeTitle = SurvivalEtaEngine.GetStr(s, "title", "");
                            break;
                        }
                    }
                }
                pred["doneSteps"] = doneCnt;
                pred["totalSteps"] = totCnt;
                pred["stepProgressPercent"] = totCnt > 0 ? (int)Math.Round((doneCnt * 100.0) / totCnt) : 0;
                pred["phaseLabel"] = isCompleted
                    ? "整场任务已完成"
                    : (!string.IsNullOrEmpty(activeTitle)
                        ? string.Format("步骤 {0}/{1} · {2}", Math.Min(totCnt, doneCnt + 1), totCnt, activeTitle)
                        : string.Format("步骤已完成 {0}/{1}", doneCnt, totCnt));
                pred["localStageSummary"] = SurvivalEtaEngine.GetStr(state, "currentActivity", "执行中");
            }
            else
            {
                var autoStages = SurvivalEtaEngine.BuildCausalAutoStages(state, totPt);
                state["autoStages"] = autoStages;
                pred["phaseLabel"] = BuildPhaseLabel(state);
                pred["localStageSummary"] = isCompleted ? "全部阶段已执行完毕" : ("当前动作: " + SurvivalEtaEngine.GetStr(state, "currentActivity", "执行中"));
            }

            state["eta"] = pred;
        }

        private static string BuildPhaseLabel(Dictionary<string, object> state)
        {
            string st = SurvivalEtaEngine.GetStr(state, "status", "running");
            if (st == "completed") return "整场任务已完成";
            if (st == "waiting_user") return "等待人工确认 (计时已冻结)";
            if (st == "canceled") return "已手动停止";
            if (st == "stopped_error") return "异常终止";
            if (st == "paused_unfinished") return "阶段已暂停";
            if (st == "retrying") return "报错修复重试期";
            if (SurvivalEtaEngine.GetInt(state, "editsCount", 0) > 0)
                return SurvivalEtaEngine.GetInt(state, "cmdsAfterEditCount", 0) > 0 ? "验证通过与交付收尾期" : "代码编写与修改期";
            if (SurvivalEtaEngine.GetInt(state, "workToolCount", 0) > 0)
                return "上下文探测与分析期";
            return "规划与推理期";
        }

        private static ArrayList BuildConcurrentTasksOverview(
            string dataDir,
            List<Dictionary<string, object>> corpus,
            JavaScriptSerializer serializer,
            out int activeCount,
            out Dictionary<string, List<int>> childRemByRoot)
        {
            activeCount = 0;
            childRemByRoot = new Dictionary<string, List<int>>();
            var result = new ArrayList();
            string stateDir = Path.Combine(dataDir, "state");
            if (!Directory.Exists(stateDir)) return result;

            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            FileInfo[] files;
            try { files = new DirectoryInfo(stateDir).GetFiles("*.json"); }
            catch { return result; }

            Array.Sort(files, (a, b) => b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc));

            var loadedStates = new List<KeyValuePair<FileInfo, Dictionary<string, object>>>();
            for (int i = 0; i < files.Length && loadedStates.Count < 16; i++)
            {
                var fi = files[i];
                if (fi.Name == "_latest.json" || fi.Name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) || fi.Name.EndsWith(".lock", StringComparison.OrdinalIgnoreCase))
                    continue;
                var st = AtomicFileStore.ReadJsonSafe(fi.FullName, serializer);
                if (st.Count == 0) continue;
                loadedStates.Add(new KeyValuePair<FileInfo, Dictionary<string, object>>(fi, st));
            }

            // First pass: collect active child subagents grouped by rootConversationId
            for (int i = 0; i < loadedStates.Count; i++)
            {
                var st = loadedStates[i].Value;
                string cid = SurvivalEtaEngine.GetStr(st, "conversationId", Path.GetFileNameWithoutExtension(loadedStates[i].Key.Name));
                string rootCid = SurvivalEtaEngine.GetStr(st, "rootConversationId", "");
                if (string.IsNullOrEmpty(rootCid) || rootCid == cid) continue;

                long updatedAt = SurvivalEtaEngine.GetLong(st, "updatedAtMs", 0L);
                string status = SurvivalEtaEngine.GetStr(st, "status", "completed");
                bool isAct = IsActiveStatus(status) && updatedAt > 0L && (nowMs - updatedAt) <= 14400000L;
                if (!isAct) continue;

                ComputeUnifiedLiveEta(st, loadedStates[i].Key.FullName, corpus, null, false, serializer);
                var cEta = st.ContainsKey("eta") ? st["eta"] as Dictionary<string, object> : null;
                int cRem = SurvivalEtaEngine.GetInt(cEta, "etaPointSec", 0);
                if (cRem > 0)
                {
                    if (!childRemByRoot.ContainsKey(rootCid)) childRemByRoot[rootCid] = new List<int>();
                    childRemByRoot[rootCid].Add(cRem);
                }
            }

            var activeItems = new List<Dictionary<string, object>>();
            var recentDoneItems = new List<Dictionary<string, object>>();

            for (int i = 0; i < loadedStates.Count; i++)
            {
                var fi = loadedStates[i].Key;
                var st = loadedStates[i].Value;
                string cid = SurvivalEtaEngine.GetStr(st, "conversationId", Path.GetFileNameWithoutExtension(fi.Name));
                string rootCid = SurvivalEtaEngine.GetStr(st, "rootConversationId", "");
                bool isChild = !string.IsNullOrEmpty(rootCid) && rootCid != cid;

                DetectExternalCancelGenerationSafe(st, cid, fi.FullName, serializer);
                string status = SurvivalEtaEngine.GetStr(st, "status", "completed");
                long updatedAt = SurvivalEtaEngine.GetLong(st, "updatedAtMs", 0L);
                bool isActive = IsActiveStatus(status) && updatedAt > 0L && (nowMs - updatedAt) <= 14400000L;

                List<int> childRems = childRemByRoot.ContainsKey(cid) ? childRemByRoot[cid] : null;
                if (isActive)
                {
                    ComputeUnifiedLiveEta(st, fi.FullName, corpus, childRems, false, serializer);
                }

                // Do not clutter top-level session list with finished child subagents
                if (isChild && !isActive) continue;

                var eta = st.ContainsKey("eta") ? st["eta"] as Dictionary<string, object> : null;
                int pct = SurvivalEtaEngine.GetInt(eta, "progressPercent", status == "completed" ? 100 : 0);
                int elapSec = SurvivalEtaEngine.GetInt(eta, "elapsedSec", (int)Math.Round(SurvivalEtaEngine.GetLong(st, "activeElapsedMs", 0L) / 1000.0));
                int remPt = SurvivalEtaEngine.GetInt(eta, "etaPointSec", 0);

                var item = new Dictionary<string, object>
                {
                    { "conversationId", cid },
                    { "shortId", cid.Length > 6 ? cid.Substring(0, 6) : cid },
                    { "title", (isChild ? "[子代理] " : "") + BuildTaskDisplayTitle(st, cid) },
                    { "status", status },
                    { "isActive", isActive },
                    { "isSubagent", isChild },
                    { "missionGeneration", SurvivalEtaEngine.GetLong(st, "missionGeneration", 1L) },
                    { "progressPercent", pct },
                    { "elapsedSec", elapSec },
                    { "etaPointSec", remPt },
                    { "etaMinSec", SurvivalEtaEngine.GetInt(eta, "etaMinSec", 0) },
                    { "etaMaxSec", SurvivalEtaEngine.GetInt(eta, "etaMaxSec", 0) },
                    { "totalPointSec", SurvivalEtaEngine.GetInt(eta, "totalPointSec", elapSec + remPt) },
                    { "scopeExpanded", SurvivalEtaEngine.GetBool(eta, "scopeExpanded", false) },
                    { "phaseLabel", SurvivalEtaEngine.GetStr(eta, "phaseLabel", "") },
                    { "modelName", SurvivalEtaEngine.GetStr(st, "modelName", "auto") },
                    { "updatedAtMs", updatedAt }
                };

                if (isActive) activeItems.Add(item);
                else if (recentDoneItems.Count < 4 && updatedAt > 0L && (nowMs - updatedAt) <= 86400000L)
                    recentDoneItems.Add(item);
            }

            activeCount = activeItems.Count;
            foreach (var a in activeItems) result.Add(a);
            foreach (var r in recentDoneItems)
            {
                if (result.Count >= 8) break;
                result.Add(r);
            }
            return result;
        }

        private static Dictionary<string, object> LoadAndComputeLiveState(
            string dataDir,
            string requestedId,
            ArrayList concurrentTasks,
            List<Dictionary<string, object>> corpus,
            Dictionary<string, List<int>> childRemByRoot,
            JavaScriptSerializer serializer)
        {
            string convId = ResolveActiveConversationId(dataDir, requestedId, serializer);
            if (string.IsNullOrWhiteSpace(requestedId) && concurrentTasks != null && concurrentTasks.Count > 0)
            {
                bool latestIsActive = false;
                string firstActiveTopLevel = "";
                foreach (object item in concurrentTasks)
                {
                    var t = item as Dictionary<string, object>;
                    if (t == null) continue;
                    bool act = SurvivalEtaEngine.GetBool(t, "isActive", false);
                    bool isSub = SurvivalEtaEngine.GetBool(t, "isSubagent", false);
                    string cid = SurvivalEtaEngine.GetStr(t, "conversationId", "");
                    if (act && !isSub && string.IsNullOrEmpty(firstActiveTopLevel)) firstActiveTopLevel = cid;
                    if (cid == convId && act) latestIsActive = true;
                }
                if (!latestIsActive && !string.IsNullOrEmpty(firstActiveTopLevel))
                    convId = firstActiveTopLevel;
            }

            string statePath = Path.Combine(dataDir, "state", convId + ".json");
            var state = AtomicFileStore.ReadJsonSafe(statePath, serializer);
            if (state.Count > 0)
            {
                DetectExternalCancelGenerationSafe(state, convId, statePath, serializer);
                List<int> childRems = childRemByRoot != null && childRemByRoot.ContainsKey(convId) ? childRemByRoot[convId] : null;
                ComputeUnifiedLiveEta(state, statePath, corpus, childRems, true, serializer);
                return state;
            }

            return new Dictionary<string, object>
            {
                { "conversationId", convId },
                { "status", "completed" },
                { "activeElapsedMs", 0 },
                { "modelName", "auto" },
                { "currentActivity", "等待新任务开始" },
                {
                    "eta", new Dictionary<string, object>
                    {
                        { "progressPercent", 0 },
                        { "timeRatioPercent", 0 },
                        { "elapsedSec", 0 },
                        { "etaPointSec", 0 },
                        { "etaMinSec", 0 },
                        { "etaMaxSec", 0 },
                        { "confidence", "medium" },
                        { "phaseLabel", "空闲 / 等待新任务" },
                        { "progressBar", "░░░░░░░░░░░░░░░░" }
                    }
                },
                { "steps", new ArrayList() },
                { "pluginBreakdownMs", new Dictionary<string, object>() }
            };
        }

        private static Dictionary<string, object> LoadCorpusSummary(
            string dataDir,
            List<Dictionary<string, object>> corpus,
            JavaScriptSerializer serializer)
        {
            int realCount = 0;
            if (corpus != null)
            {
                for (int i = 0; i < corpus.Count; i++)
                {
                    if (!SurvivalEtaEngine.GetBool(corpus[i], "isBootstrap", false) && !SurvivalEtaEngine.GetBool(corpus[i], "ambiguousIdle", false))
                        realCount++;
                }
            }
            return new Dictionary<string, object>
            {
                { "enabled", true },
                { "engineVersion", AtomicFileStore.EngineVersion },
                { "algorithm", "Empirical Conditional Survival Quantiles (P10–P50–P90)" },
                { "corpusSampleCount", realCount },
                { "promptSampleCount", realCount }
            };
        }

        private static Dictionary<string, object> LoadAccuracyAndCheckpointLedger(string dataDir, JavaScriptSerializer serializer)
        {
            int learnedBuckets = 0;
            var ewma = AtomicFileStore.ReadJsonSafe(Path.Combine(dataDir, "history", "ewma.json"), serializer);
            if (ewma != null) learnedBuckets = ewma.Count;

            var recent = new ArrayList();
            int totalV2Missions = 0;
            int coveredAt15s = 0, evaluatedAt15s = 0;
            var errsAt15s = new List<double>();

            // Prefer V2 immutable mission_eval_ledger.jsonl entries when present!
            string v2LedgerPath = Path.Combine(dataDir, "history", "mission_eval_ledger.jsonl");
            var v2Rows = new List<Dictionary<string, object>>();
            if (File.Exists(v2LedgerPath))
            {
                try
                {
                    using (var fs = new FileStream(v2LedgerPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var sr = new StreamReader(fs, Encoding.UTF8))
                    {
                        string ln;
                        while ((ln = sr.ReadLine()) != null)
                        {
                            if (string.IsNullOrWhiteSpace(ln)) continue;
                            try
                            {
                                var r = serializer.Deserialize<Dictionary<string, object>>(ln);
                                if (r != null && SurvivalEtaEngine.GetInt(r, "actualActiveSec", 0) >= 2) v2Rows.Add(r);
                            }
                            catch { }
                        }
                    }
                }
                catch { }
            }

            totalV2Missions = v2Rows.Count;
            for (int i = 0; i < v2Rows.Count; i++)
            {
                var r = v2Rows[i];
                int actS = SurvivalEtaEngine.GetInt(r, "actualActiveSec", 0);
                var fc = r.ContainsKey("frozenCheckpoints") ? r["frozenCheckpoints"] as Dictionary<string, object> : null;
                var t15 = fc != null && fc.ContainsKey("t15") ? fc["t15"] as Dictionary<string, object> : null;
                if (t15 != null && SurvivalEtaEngine.GetStr(t15, "status", "") == "predicted" && actS > 15)
                {
                    int trueRem = actS - 15;
                    int pRem = SurvivalEtaEngine.GetInt(t15, "etaPointSec", 0);
                    int minR = SurvivalEtaEngine.GetInt(t15, "etaMinSec", 0);
                    int maxR = SurvivalEtaEngine.GetInt(t15, "etaMaxSec", 0);
                    evaluatedAt15s++;
                    if (trueRem >= minR && trueRem <= maxR) coveredAt15s++;
                    errsAt15s.Add(Math.Abs(pRem - trueRem));
                }
            }

            int takeV2 = Math.Min(6, v2Rows.Count);
            for (int i = v2Rows.Count - 1; i >= v2Rows.Count - takeV2 && i >= 0; i--)
            {
                var r = v2Rows[i];
                int actS = SurvivalEtaEngine.GetInt(r, "actualActiveSec", 0);
                string cid = SurvivalEtaEngine.GetStr(r, "conversationId", "");
                var fc = r.ContainsKey("frozenCheckpoints") ? r["frozenCheckpoints"] as Dictionary<string, object> : null;
                var cpSnap = (fc != null && fc.ContainsKey("t15") && SurvivalEtaEngine.GetStr(fc["t15"] as Dictionary<string, object>, "status", "") == "predicted")
                    ? (fc["t15"] as Dictionary<string, object>)
                    : (fc != null && fc.ContainsKey("t0") ? fc["t0"] as Dictionary<string, object> : null);
                string cpLabel = (cpSnap != null && SurvivalEtaEngine.GetInt(cpSnap, "checkpointSec", 0) == 15) ? "15s快照" : "0s起步";
                int totPt = cpSnap != null ? SurvivalEtaEngine.GetInt(cpSnap, "totalPointSec", actS) : actS;
                int totMin = cpSnap != null ? SurvivalEtaEngine.GetInt(cpSnap, "totalMinSec", totPt) : totPt;
                int totMax = cpSnap != null ? SurvivalEtaEngine.GetInt(cpSnap, "totalMaxSec", totPt) : totPt;
                bool inRange = actS >= totMin && actS <= totMax;
                int absErr = Math.Abs(totPt - actS);

                recent.Add(new Dictionary<string, object>
                {
                    { "timestampMs", SurvivalEtaEngine.GetLong(r, "timestampMs", 0L) },
                    { "conversationId", cid },
                    { "shortId", cid.Length > 6 ? cid.Substring(0, 6) : cid },
                    { "taskTitle", string.Format("#{0} ({1})", SurvivalEtaEngine.GetStr(r, "missionId", cid.Length > 6 ? cid.Substring(0, 6) : cid), SurvivalEtaEngine.GetStr(r, "promptIntent", "task")) },
                    { "checkpointLabel", cpLabel },
                    { "predTotalPointSec", totPt },
                    { "predTotalMinSec", totMin },
                    { "predTotalMaxSec", totMax },
                    { "actualTotalSec", actS },
                    { "absErrSec", absErr },
                    { "withinRange", inRange },
                    { "isV2Checkpoint", true }
                });
            }

            errsAt15s.Sort();
            double medAe15 = errsAt15s.Count > 0 ? errsAt15s[errsAt15s.Count / 2] : 0.0;
            double covPct15 = evaluatedAt15s > 0 ? Math.Round((coveredAt15s * 100.0) / evaluatedAt15s, 1) : 0.0;

            return new Dictionary<string, object>
            {
                { "totalV2Missions", totalV2Missions },
                { "evaluatedAt15sCount", evaluatedAt15s },
                { "t15sCoveragePct", covPct15 },
                { "t15sMedAeSec", Math.Round(medAe15, 1) },
                { "learnedBuckets", learnedBuckets },
                { "recent", recent }
            };
        }

        private static string BuildTaskDisplayTitle(Dictionary<string, object> st, string cid)
        {
            string shortId = !string.IsNullOrEmpty(cid) && cid.Length > 6 ? cid.Substring(0, 6) : (cid ?? "task");
            string prompt = ExplicitTargetParser.ExtractUserRequestOnly(SurvivalEtaEngine.GetStr(st, "lastUserInput", ""))
                .Replace("\r", " ").Replace("\n", " ").Trim();
            while (prompt.Contains("  ")) prompt = prompt.Replace("  ", " ");
            if (!string.IsNullOrEmpty(prompt))
                return prompt.Length > 24 ? (prompt.Substring(0, 24) + "…") : prompt;
            string focus = SurvivalEtaEngine.GetStr(st, "focusTitle", "").Trim();
            if (!string.IsNullOrEmpty(focus))
                return focus.Length > 24 ? (focus.Substring(0, 24) + "…") : focus;
            return "会话 #" + shortId;
        }

        private static void WriteResponse(object id, object result, object error, JavaScriptSerializer serializer)
        {
            var resp = new Dictionary<string, object>
            {
                { "jsonrpc", "2.0" },
                { "id", id }
            };
            if (error != null) resp["error"] = error;
            else resp["result"] = result;
            byte[] bytes = new UTF8Encoding(false).GetBytes(serializer.Serialize(resp) + "\n");
            Stream stdout = Console.OpenStandardOutput();
            stdout.Write(bytes, 0, bytes.Length);
            stdout.Flush();
        }
    }
}
