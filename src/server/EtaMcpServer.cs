using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

namespace AntigravityTaskEta
{
    public static class EtaMcpServer
    {
        private const string AppUri = "ui://task-eta/app.html";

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
                {
                    dataDir = agyPluginData;
                }
                else
                {
                    string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                    dataDir = Path.Combine(localApp, "antigravity-task-eta");
                }
            }

            var serializer = new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024 };
            using (var reader = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    Dictionary<string, object> req;
                    try
                    {
                        req = serializer.Deserialize<Dictionary<string, object>>(line);
                    }
                    catch
                    {
                        continue;
                    }
                    if (req == null) continue;

                    string method = req.ContainsKey("method") && req["method"] != null ? Convert.ToString(req["method"]) : "";
                    bool hasId = req.ContainsKey("id");
                    object id = hasId ? req["id"] : null;
                    var reqParams = req.ContainsKey("params") ? req["params"] as Dictionary<string, object> : null;

                    if (!hasId)
                    {
                        continue;
                    }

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
                            { "version", "0.1.0" }
                        }
                    }
                };
            }
            if (method == "ping" || method == "logging/setLevel")
            {
                return new Dictionary<string, object>();
            }
            if (method == "prompts/list")
            {
                return new Dictionary<string, object> { { "prompts", new object[0] } };
            }
            if (method == "resources/templates/list")
            {
                return new Dictionary<string, object> { { "resourceTemplates", new object[0] } };
            }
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
                                { "name", "Task ETA & Progress Bar Dashboard" },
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
                                { "description", "Opens the interactive Task ETA & Progress Bar widget showing live completion percentage, remaining time (P50-P80), step waterfall, and cross-plugin latency breakdown." },
                                {
                                    "inputSchema", new Dictionary<string, object>
                                    {
                                        { "type", "object" },
                                        {
                                            "properties", new Dictionary<string, object>
                                            {
                                                { "conversationId", new Dictionary<string, object> { { "type", "string" }, { "description", "Optional conversation ID (defaults to latest active session)." } } }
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
                                { "description", "Returns live task progress bar metrics, remaining time estimate, and plugin/tool latency breakdown." },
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
                                { "description", "Open interoperability endpoint allowing external workflows, long-running scripts, or partner plugins to push exact sub-step progress (0-100%) into the Task ETA progress bar." },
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
                    var state = LoadLatestOrSpecificState(dataDir, convId, serializer);

                    // Attach live UI file version & optional hot-reload HTML bundle so open tabs self-upgrade automatically!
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
                    int pct = eta != null && eta.ContainsKey("progressPercent") ? Convert.ToInt32(eta["progressPercent"]) : 0;
                    string bar = eta != null && eta.ContainsKey("progressBar") ? Convert.ToString(eta["progressBar"]) : "░░░░░░░░░░░░░░░░";
                    int elapSec = eta != null && eta.ContainsKey("elapsedSec") ? Convert.ToInt32(eta["elapsedSec"]) : 0;
                    int minSec = eta != null && eta.ContainsKey("etaMinSec") ? Convert.ToInt32(eta["etaMinSec"]) : 0;
                    int maxSec = eta != null && eta.ContainsKey("etaMaxSec") ? Convert.ToInt32(eta["etaMaxSec"]) : 0;
                    int totMinSec = eta != null && eta.ContainsKey("totalMinSec") ? Convert.ToInt32(eta["totalMinSec"]) : (elapSec + minSec);
                    int totMaxSec = eta != null && eta.ContainsKey("totalMaxSec") ? Convert.ToInt32(eta["totalMaxSec"]) : (elapSec + maxSec);
                    int initMinSec = eta != null && eta.ContainsKey("initialTotalMinSec") ? Convert.ToInt32(eta["initialTotalMinSec"]) : totMinSec;
                    int initMaxSec = eta != null && eta.ContainsKey("initialTotalMaxSec") ? Convert.ToInt32(eta["initialTotalMaxSec"]) : totMaxSec;
                    string summary = string.Format(
                        "Mission Progress: [{0}] {1}% | Total Est: ~{2}s-{3}s (Baseline: ~{4}s-{5}s) | Elapsed: {6}s | Remaining: ~{7}s-{8}s",
                        bar, pct, totMinSec, totMaxSec, initMinSec, initMaxSec, elapSec, minSec, maxSec
                    );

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
                    File.WriteAllText(Path.Combine(extDir, convId + ".json"), serializer.Serialize(extObj), new UTF8Encoding(false));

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
            if (File.Exists(latestPath))
            {
                try
                {
                    var d = serializer.Deserialize<Dictionary<string, object>>(File.ReadAllText(latestPath, Encoding.UTF8));
                    if (d != null && d.ContainsKey("latestConversationId"))
                        return Convert.ToString(d["latestConversationId"]);
                }
                catch { }
            }
            return "default";
        }

        private static Dictionary<string, object> LoadLatestOrSpecificState(string dataDir, string requestedId, JavaScriptSerializer serializer)
        {
            string convId = ResolveActiveConversationId(dataDir, requestedId, serializer);
            string statePath = Path.Combine(dataDir, "state", convId + ".json");
            if (File.Exists(statePath))
            {
                try
                {
                    var d = serializer.Deserialize<Dictionary<string, object>>(File.ReadAllText(statePath, Encoding.UTF8));
                    if (d != null)
                    {
                        DetectExternalCancelOrIdle(d, convId, statePath, serializer);
                        InterpolateInFlightWallClock(d);
                        return d;
                    }
                }
                catch { }
            }
            return new Dictionary<string, object>
            {
                { "conversationId", convId },
                { "status", "running" },
                { "activeElapsedMs", 0 },
                { "modelName", "auto" },
                { "currentActivity", "等待新任务开始" },
                {
                    "eta", new Dictionary<string, object>
                    {
                        { "progressPercent", 0 },
                        { "etaMinSec", 0 },
                        { "etaMaxSec", 0 },
                        { "confidence", "medium" },
                        { "phaseLabel", "空闲 / 等待首个步骤" },
                        { "progressBar", "░░░░░░░░░░░░░░░░" }
                    }
                },
                { "steps", new ArrayList() },
                { "pluginBreakdownMs", new Dictionary<string, object>() }
            };
        }

        private static void DetectExternalCancelOrIdle(Dictionary<string, object> state, string convId, string statePath, JavaScriptSerializer serializer)
        {
            // Secondary safety net: when user clicks Cancel mid-LLM-stream, Antigravity aborts without running Stop hooks,
            // leaving state["status"] == "running", while updating conversation_summaries.db(-wal) to CASCADE_RUN_STATUS_IDLE!
            string status = state.ContainsKey("status") && state["status"] != null ? Convert.ToString(state["status"]) : "";
            if (status != "running" && status != "retrying") return;

            long updatedAt = state.ContainsKey("updatedAtMs") && state["updatedAtMs"] != null ? Convert.ToInt64(state["updatedAtMs"]) : 0L;
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            // Give a 3.5s grace window right after turn startup before checking summary DB
            if (updatedAt <= 0L || (nowMs - updatedAt) < 3500L) return;

            try
            {
                string customAgyDir = Environment.GetEnvironmentVariable("AGY_SUMMARY_DIR");
                string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                string agyDir = !string.IsNullOrWhiteSpace(customAgyDir) ? customAgyDir : Path.Combine(userProfile, ".gemini", "antigravity");
                string hostStatus = ReadLatestCascadeRunStatus(Path.Combine(agyDir, "conversation_summaries.db-wal"), convId);
                if (string.IsNullOrEmpty(hostStatus))
                {
                    hostStatus = ReadLatestCascadeRunStatus(Path.Combine(agyDir, "conversation_summaries.db"), convId);
                }

                if (hostStatus == "CASCADE_RUN_STATUS_IDLE" || hostStatus == "CASCADE_RUN_STATUS_CANCELED")
                {
                    // Commit in-flight wall-clock up to abort detection and freeze forever!
                    long inFlightMs = Math.Max(0L, Math.Min(3600000L, nowMs - updatedAt));
                    long baseActive = state.ContainsKey("activeElapsedMs") && state["activeElapsedMs"] != null ? Convert.ToInt64(state["activeElapsedMs"]) : 0L;
                    long frozenActiveMs = baseActive + inFlightMs;
                    int frozenSec = (int)Math.Round(frozenActiveMs / 1000.0);

                    state["activeElapsedMs"] = frozenActiveMs;
                    state["updatedAtMs"] = nowMs;
                    state["status"] = "canceled";
                    state["backgroundActive"] = false;
                    state["currentInvocationStartMs"] = 0L;
                    state["currentToolStartMs"] = 0L;
                    state["currentActivity"] = "已停止 (检测到会话已中断/结束)";

                    var eta = state.ContainsKey("eta") ? state["eta"] as Dictionary<string, object> : null;
                    if (eta != null)
                    {
                        int oldTotPoint = eta.ContainsKey("totalPointSec") ? Convert.ToInt32(eta["totalPointSec"]) : Math.Max(frozenSec + 5, 20);
                        int frozenPct = oldTotPoint > 0 ? Math.Max(2, Math.Min(96, (int)Math.Round((frozenSec / (double)oldTotPoint) * 100.0))) : 0;
                        int prevPct = eta.ContainsKey("progressPercent") ? Convert.ToInt32(eta["progressPercent"]) : 0;
                        if (frozenPct < prevPct && prevPct < 96) frozenPct = prevPct;
                        eta["elapsedSec"] = frozenSec;
                        eta["progressPercent"] = frozenPct;
                        eta["phaseLabel"] = "已手动停止";
                    }

                    try
                    {
                        string tmp = statePath + ".tmp";
                        File.WriteAllText(tmp, serializer.Serialize(state), new UTF8Encoding(false));
                        if (File.Exists(statePath)) File.Delete(statePath);
                        File.Move(tmp, statePath);
                    }
                    catch { }
                }
            }
            catch { }
        }

        private static string ReadLatestCascadeRunStatus(string dbFile, string convId)
        {
            if (string.IsNullOrEmpty(convId) || !File.Exists(dbFile)) return "";
            try
            {
                using (var fs = new FileStream(dbFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    long len = fs.Length;
                    if (len <= 0L) return "";
                    // Scan entire WAL (usually <2MB) or tail/body of main DB in chunks
                    int readBytes = (int)Math.Min(len, 12L * 1024L * 1024L);
                    if (len > readBytes) fs.Seek(len - readBytes, SeekOrigin.Begin);
                    byte[] buf = new byte[readBytes];
                    int n = fs.Read(buf, 0, readBytes);
                    string ascii = Encoding.ASCII.GetString(buf, 0, n);

                    string lastStatus = "";
                    int searchFrom = 0;
                    while (true)
                    {
                        int idx = ascii.IndexOf(convId, searchFrom, StringComparison.Ordinal);
                        if (idx < 0) break;
                        int windowEnd = Math.Min(ascii.Length, idx + 1800);
                        string window = ascii.Substring(idx, windowEnd - idx);
                        int stIdx = window.IndexOf("CASCADE_RUN_STATUS_", StringComparison.Ordinal);
                        if (stIdx >= 0)
                        {
                            int end = stIdx + "CASCADE_RUN_STATUS_".Length;
                            while (end < window.Length && (char.IsUpper(window[end]) || window[end] == '_')) end++;
                            lastStatus = window.Substring(stIdx, end - stIdx);
                        }
                        searchFrom = idx + convId.Length;
                    }
                    return lastStatus;
                }
            }
            catch
            {
                return "";
            }
        }

        private static void InterpolateInFlightWallClock(Dictionary<string, object> state)
        {
            string status = state.ContainsKey("status") && state["status"] != null ? Convert.ToString(state["status"]) : "";
            if (status != "running" && status != "retrying" && status != "background_running")
                return;

            long updatedAt = state.ContainsKey("updatedAtMs") && state["updatedAtMs"] != null ? Convert.ToInt64(state["updatedAtMs"]) : 0L;
            if (updatedAt <= 0L) return;

            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            long inFlightMs = Math.Max(0L, nowMs - updatedAt);
            if (inFlightMs <= 0L || inFlightMs > 14400000L) return;

            long baseActive = state.ContainsKey("activeElapsedMs") && state["activeElapsedMs"] != null ? Convert.ToInt64(state["activeElapsedMs"]) : 0L;
            long liveActive = baseActive + inFlightMs;
            long expTarget = state.ContainsKey("explicitTargetSec") && state["explicitTargetSec"] != null ? Convert.ToInt64(state["explicitTargetSec"]) : 0L;
            long missionStart = state.ContainsKey("missionStartedAtMs") && state["missionStartedAtMs"] != null ? Convert.ToInt64(state["missionStartedAtMs"]) : 0L;
            if (expTarget > 0L && missionStart > 0L && nowMs >= missionStart && (nowMs - missionStart) <= 14400000L)
            {
                liveActive = Math.Max(liveActive, nowMs - missionStart);
                long agentOnly = state.ContainsKey("agentActiveMs") && state["agentActiveMs"] != null ? Convert.ToInt64(state["agentActiveMs"]) : baseActive;
                state["agentActiveMs"] = agentOnly + (status != "background_running" ? inFlightMs : 0L);
                state["backgroundElapsedMs"] = Math.Max(0L, liveActive - Convert.ToInt64(state["agentActiveMs"]));
            }
            else if (status == "background_running")
            {
                long baseBg = state.ContainsKey("backgroundElapsedMs") && state["backgroundElapsedMs"] != null ? Convert.ToInt64(state["backgroundElapsedMs"]) : 0L;
                state["backgroundElapsedMs"] = baseBg + inFlightMs;
            }
            else
            {
                long baseAgent = state.ContainsKey("agentActiveMs") && state["agentActiveMs"] != null ? Convert.ToInt64(state["agentActiveMs"]) : 0L;
                state["agentActiveMs"] = baseAgent + inFlightMs;
            }
            state["activeElapsedMs"] = liveActive;

            // Live-interpolate in-flight LLM thinking or active tool execution into pluginBreakdownMs & active stage!
            long invStart = state.ContainsKey("currentInvocationStartMs") && state["currentInvocationStartMs"] != null ? Convert.ToInt64(state["currentInvocationStartMs"]) : 0L;
            long toolStart = state.ContainsKey("currentToolStartMs") && state["currentToolStartMs"] != null ? Convert.ToInt64(state["currentToolStartMs"]) : 0L;
            string curTool = state.ContainsKey("currentToolName") && state["currentToolName"] != null ? Convert.ToString(state["currentToolName"]) : "";

            var bd = state.ContainsKey("pluginBreakdownMs") ? state["pluginBreakdownMs"] as Dictionary<string, object> : null;
            if (bd == null)
            {
                bd = new Dictionary<string, object>();
                state["pluginBreakdownMs"] = bd;
            }

            string activeStageField = "llmMs";
            if (invStart > 0L && status != "background_running")
            {
                long curLlm = bd.ContainsKey("LLM Thinking") ? Convert.ToInt64(bd["LLM Thinking"]) : 0L;
                bd["LLM Thinking"] = curLlm + inFlightMs;
                activeStageField = "llmMs";
            }
            else if (toolStart > 0L && status != "background_running")
            {
                string bName = curTool == "run_command" ? "Shell & Commands" : (curTool.StartsWith("mcp_") ? "Plugin: " + curTool.Substring(4).Split('_')[0] : "Core Tools");
                long curVal = bd.ContainsKey(bName) ? Convert.ToInt64(bd[bName]) : 0L;
                bd[bName] = curVal + inFlightMs;
                activeStageField = curTool == "run_command" ? "cmdMs" : (curTool.StartsWith("mcp_") ? "pluginMs" : "coreToolMs");
            }

            var stageList = (state.ContainsKey("steps") && (state["steps"] as ArrayList) != null && (state["steps"] as ArrayList).Count > 0)
                ? (state["steps"] as ArrayList)
                : (state.ContainsKey("autoStages") ? state["autoStages"] as ArrayList : null);
            if (stageList != null)
            {
                foreach (object item in stageList)
                {
                    var stg = item as Dictionary<string, object>;
                    if (stg != null && stg.ContainsKey("status") && Convert.ToString(stg["status"]) == "in_progress")
                    {
                        long prevFieldMs = stg.ContainsKey(activeStageField) && stg[activeStageField] != null ? Convert.ToInt64(stg[activeStageField]) : 0L;
                        stg[activeStageField] = prevFieldMs + inFlightMs;
                        break;
                    }
                }
            }

            var eta = state.ContainsKey("eta") ? state["eta"] as Dictionary<string, object> : null;
            if (eta != null)
            {
                int liveElapsedSec = (int)Math.Round(liveActive / 1000.0);
                int prevSnapElapsed = eta.ContainsKey("elapsedSec") ? Convert.ToInt32(eta["elapsedSec"]) : liveElapsedSec;
                int deltaElapsedSec = Math.Max(0, liveElapsedSec - prevSnapElapsed);
                int oldRemMin = eta.ContainsKey("etaMinSec") ? Convert.ToInt32(eta["etaMinSec"]) : 15;
                int oldRemMax = eta.ContainsKey("etaMaxSec") ? Convert.ToInt32(eta["etaMaxSec"]) : 25;
                int oldRemPoint = eta.ContainsKey("etaPointSec") ? Convert.ToInt32(eta["etaPointSec"]) : ((oldRemMin + oldRemMax) / 2);

                double diffRem = (double)oldRemPoint - (double)deltaElapsedSec;
                double tauRem = Math.Max(1.0, oldRemPoint * 0.075);
                double softRem = 0.5 * (diffRem + Math.Sqrt(diffRem * diffRem + 4.0 * tauRem * tauRem));
                double tailRem = deltaElapsedSec > oldRemPoint ? (deltaElapsedSec - oldRemPoint) * 0.18 : 0.0;
                int liveRemPoint = (int)Math.Max(1, Math.Round(softRem + tailRem));

                int halfSpan = Math.Max(1, (oldRemMax - oldRemMin) / 2);
                int liveRemMin = Math.Max(1, liveRemPoint - halfSpan);
                int liveRemMax = Math.Max(liveRemMin + 2, liveRemPoint + halfSpan);

                int liveTotalPoint = liveElapsedSec + liveRemPoint;
                int prevPct = eta.ContainsKey("progressPercent") ? Convert.ToInt32(eta["progressPercent"]) : 2;
                int livePct = liveTotalPoint > 0
                    ? (int)Math.Round((liveElapsedSec / (double)liveTotalPoint) * 100.0)
                    : prevPct;
                livePct = Math.Max(2, Math.Min(96, livePct));
                if (livePct < prevPct && prevPct < 96)
                {
                    livePct = prevPct;
                }
                int filled = Math.Max(0, Math.Min(16, (int)Math.Round((livePct / 100.0) * 16)));
                string liveBar = new string('\u2588', filled) + new string('\u2591', 16 - filled);

                eta["progressPercent"] = livePct;
                eta["progressBar"] = liveBar;
                eta["elapsedSec"] = liveElapsedSec;
                eta["etaPointSec"] = liveRemPoint;
                eta["etaMinSec"] = liveRemMin;
                eta["etaMaxSec"] = liveRemMax;
                eta["totalPointSec"] = liveTotalPoint;
                eta["totalMinSec"] = liveElapsedSec + liveRemMin;
                eta["totalMaxSec"] = liveElapsedSec + liveRemMax;
            }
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
            byte[] bytes = Encoding.UTF8.GetBytes(serializer.Serialize(resp) + "\n");
            Stream stdout = Console.OpenStandardOutput();
            stdout.Write(bytes, 0, bytes.Length);
            stdout.Flush();
        }
    }
}
