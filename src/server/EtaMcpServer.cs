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
                            { "version", "0.4.0" }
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

                    int activeTaskCount;
                    ArrayList concurrentTasks = BuildConcurrentTasksOverview(dataDir, serializer, out activeTaskCount);
                    var state = LoadLatestOrSpecificState(dataDir, convId, concurrentTasks, serializer);
                    state["_concurrentTasks"] = concurrentTasks;
                    state["_activeTaskCount"] = activeTaskCount;
                    state["_accuracyLedger"] = LoadAccuracyLedgerSummary(dataDir, serializer);
                    state["_mlSummary"] = LoadMlModelSummary(dataDir, serializer);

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
                        "Mission Progress: [{0}] {1}% | Active Tasks: {2} | Total Est: ~{3}s-{4}s (Baseline: ~{5}s-{6}s) | Elapsed: {7}s | Remaining: ~{8}s-{9}s",
                        bar, pct, activeTaskCount, totMinSec, totMaxSec, initMinSec, initMaxSec, elapSec, minSec, maxSec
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

        private static bool IsActiveStatus(string status)
        {
            return status == "running" || status == "retrying" || status == "background_running" || status == "waiting_user";
        }

        private static string BuildTaskDisplayTitle(Dictionary<string, object> st, string cid)
        {
            string shortId = !string.IsNullOrEmpty(cid) && cid.Length > 6 ? cid.Substring(0, 6) : (cid ?? "task");
            string prompt = st != null && st.ContainsKey("lastUserInput") && st["lastUserInput"] != null ? Convert.ToString(st["lastUserInput"]) : "";
            prompt = prompt.Replace("<USER_REQUEST>", "").Replace("</USER_REQUEST>", "").Replace("\r", " ").Replace("\n", " ").Trim();
            while (prompt.Contains("  ")) prompt = prompt.Replace("  ", " ");
            if (!string.IsNullOrEmpty(prompt))
            {
                return prompt.Length > 24 ? (prompt.Substring(0, 24) + "…") : prompt;
            }
            if (st != null && st.ContainsKey("steps"))
            {
                var steps = st["steps"] as ArrayList;
                if (steps != null && steps.Count > 0)
                {
                    var s0 = steps[0] as Dictionary<string, object>;
                    if (s0 != null && s0.ContainsKey("title"))
                    {
                        bool isAuto = s0.ContainsKey("isAutoStage") && s0["isAutoStage"] != null && Convert.ToBoolean(s0["isAutoStage"]);
                        if (!isAuto)
                        {
                            string t0 = Convert.ToString(s0["title"]).Trim();
                            if (!string.IsNullOrEmpty(t0)) return t0.Length > 24 ? (t0.Substring(0, 24) + "…") : t0;
                        }
                    }
                }
            }
            return "会话 #" + shortId;
        }

        private static ArrayList BuildConcurrentTasksOverview(string dataDir, JavaScriptSerializer serializer, out int activeCount)
        {
            activeCount = 0;
            var result = new ArrayList();
            string stateDir = Path.Combine(dataDir, "state");
            if (!Directory.Exists(stateDir)) return result;

            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            FileInfo[] files;
            try
            {
                var di = new DirectoryInfo(stateDir);
                files = di.GetFiles("*.json");
            }
            catch { return result; }

            Array.Sort(files, (a, b) => b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc));

            var activeItems = new List<Dictionary<string, object>>();
            var recentDoneItems = new List<Dictionary<string, object>>();

            int inspected = 0;
            foreach (var fi in files)
            {
                if (fi.Name == "_latest.json" || fi.Name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) continue;
                if (inspected >= 12) break;
                inspected++;

                try
                {
                    var st = serializer.Deserialize<Dictionary<string, object>>(File.ReadAllText(fi.FullName, Encoding.UTF8));
                    if (st == null) continue;
                    string cid = st.ContainsKey("conversationId") && st["conversationId"] != null
                        ? Convert.ToString(st["conversationId"])
                        : Path.GetFileNameWithoutExtension(fi.Name);
                    long updatedAt = st.ContainsKey("updatedAtMs") && st["updatedAtMs"] != null ? Convert.ToInt64(st["updatedAtMs"]) : 0L;

                    DetectExternalCancelOrIdle(st, cid, fi.FullName, serializer);
                    string status = st.ContainsKey("status") && st["status"] != null ? Convert.ToString(st["status"]) : "completed";

                    // Auto-expire zombie running states older than 4 hours without updates
                    bool isActive = IsActiveStatus(status) && (updatedAt > 0L && (nowMs - updatedAt) <= 14400000L);
                    if (isActive)
                    {
                        InterpolateInFlightWallClock(st);
                    }

                    var eta = st.ContainsKey("eta") ? st["eta"] as Dictionary<string, object> : null;
                    int pct = eta != null && eta.ContainsKey("progressPercent") ? Convert.ToInt32(eta["progressPercent"]) : (status == "completed" ? 100 : 0);
                    int elapSec = eta != null && eta.ContainsKey("elapsedSec") ? Convert.ToInt32(eta["elapsedSec"]) : (int)Math.Round(Convert.ToDouble(st.ContainsKey("activeElapsedMs") ? st["activeElapsedMs"] : 0) / 1000.0);
                    int remPoint = eta != null && eta.ContainsKey("etaPointSec") ? Convert.ToInt32(eta["etaPointSec"]) : 0;
                    int remMin = eta != null && eta.ContainsKey("etaMinSec") ? Convert.ToInt32(eta["etaMinSec"]) : 0;
                    int remMax = eta != null && eta.ContainsKey("etaMaxSec") ? Convert.ToInt32(eta["etaMaxSec"]) : 0;
                    int totPoint = eta != null && eta.ContainsKey("totalPointSec") ? Convert.ToInt32(eta["totalPointSec"]) : (elapSec + remPoint);
                    string phaseLabel = eta != null && eta.ContainsKey("phaseLabel") ? Convert.ToString(eta["phaseLabel"]) : "";
                    string modelName = st.ContainsKey("modelName") && st["modelName"] != null ? Convert.ToString(st["modelName"]) : "auto";
                    string shortId = cid.Length > 6 ? cid.Substring(0, 6) : cid;

                    var item = new Dictionary<string, object>
                    {
                        { "conversationId", cid },
                        { "shortId", shortId },
                        { "title", BuildTaskDisplayTitle(st, cid) },
                        { "status", status },
                        { "isActive", isActive },
                        { "progressPercent", pct },
                        { "elapsedSec", elapSec },
                        { "etaPointSec", remPoint },
                        { "etaMinSec", remMin },
                        { "etaMaxSec", remMax },
                        { "totalPointSec", totPoint },
                        { "phaseLabel", phaseLabel },
                        { "modelName", modelName },
                        { "updatedAtMs", updatedAt }
                    };

                    if (isActive)
                    {
                        activeItems.Add(item);
                    }
                    else if (recentDoneItems.Count < 4 && updatedAt > 0L && (nowMs - updatedAt) <= 86400000L)
                    {
                        recentDoneItems.Add(item);
                    }
                }
                catch { }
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

        private static Dictionary<string, object> LoadMlModelSummary(string dataDir, JavaScriptSerializer serializer)
        {
            string mlPath = Path.Combine(dataDir, "history", "ml_model.json");
            if (File.Exists(mlPath))
            {
                try
                {
                    var ml = serializer.Deserialize<Dictionary<string, object>>(File.ReadAllText(mlPath, Encoding.UTF8));
                    if (ml != null)
                    {
                        int pCnt = ml.ContainsKey("promptSampleCount") && ml["promptSampleCount"] != null ? Convert.ToInt32(ml["promptSampleCount"]) : 0;
                        int sCnt = ml.ContainsKey("stepsSampleCount") && ml["stepsSampleCount"] != null ? Convert.ToInt32(ml["stepsSampleCount"]) : 0;
                        int dCnt = ml.ContainsKey("dynamicSampleCount") && ml["dynamicSampleCount"] != null ? Convert.ToInt32(ml["dynamicSampleCount"]) : 0;
                        int oCnt = ml.ContainsKey("onlineUpdatesCount") && ml["onlineUpdatesCount"] != null ? Convert.ToInt32(ml["onlineUpdatesCount"]) : 0;
                        return new Dictionary<string, object>
                        {
                            { "enabled", pCnt >= 5 },
                            { "algorithm", ml.ContainsKey("algorithm") ? ml["algorithm"] : "Log-Bayesian Ridge RLS" },
                            { "promptSampleCount", pCnt },
                            { "stepsSampleCount", sCnt },
                            { "dynamicSampleCount", dCnt },
                            { "onlineUpdatesCount", oCnt },
                            { "cvSummary", ml.ContainsKey("cvSummary") ? ml["cvSummary"] : null }
                        };
                    }
                }
                catch { }
            }
            return new Dictionary<string, object>
            {
                { "enabled", false },
                { "promptSampleCount", 0 },
                { "stepsSampleCount", 0 },
                { "dynamicSampleCount", 0 },
                { "onlineUpdatesCount", 0 }
            };
        }

        private static Dictionary<string, object> LoadAccuracyLedgerSummary(string dataDir, JavaScriptSerializer serializer)
        {
            int learnedBuckets = 0;
            string ewmaPath = Path.Combine(dataDir, "history", "ewma.json");
            if (File.Exists(ewmaPath))
            {
                try
                {
                    var ewma = serializer.Deserialize<Dictionary<string, object>>(File.ReadAllText(ewmaPath, Encoding.UTF8));
                    if (ewma != null) learnedBuckets = ewma.Count;
                }
                catch { }
            }

            var recent = new ArrayList();
            int totalSamples = 0;
            double sumAcc = 0.0;
            int accCount = 0;

            string ledgerPath = Path.Combine(dataDir, "history", "accuracy_log.jsonl");
            if (File.Exists(ledgerPath))
            {
                try
                {
                    string[] lines = File.ReadAllLines(ledgerPath, Encoding.UTF8);
                    var validEntries = new List<Dictionary<string, object>>();
                    for (int i = 0; i < lines.Length; i++)
                    {
                        if (string.IsNullOrWhiteSpace(lines[i])) continue;
                        try
                        {
                            var row = serializer.Deserialize<Dictionary<string, object>>(lines[i]);
                            if (row != null)
                            {
                                double actCheck = row.ContainsKey("actualTotalSec") && row["actualTotalSec"] != null ? Convert.ToDouble(row["actualTotalSec"]) : 0.0;
                                if (actCheck >= 2.0) validEntries.Add(row);
                            }
                        }
                        catch { }
                    }

                    totalSamples = validEntries.Count;
                    int avgWindow = Math.Min(10, validEntries.Count);
                    for (int i = validEntries.Count - 1; i >= validEntries.Count - avgWindow && i >= 0; i--)
                    {
                        var r = validEntries[i];
                        double initM = r.ContainsKey("initialMidSec") && r["initialMidSec"] != null ? Convert.ToDouble(r["initialMidSec"]) : 0.0;
                        double actS = r.ContainsKey("actualTotalSec") && r["actualTotalSec"] != null ? Convert.ToDouble(r["actualTotalSec"]) : 0.0;
                        double acc = (initM > 0.0 && actS > 0.0)
                            ? Math.Round((Math.Min(initM, actS) / Math.Max(initM, actS)) * 100.0, 1)
                            : 85.0;
                        sumAcc += acc;
                        accCount++;
                    }

                    int take = Math.Min(6, validEntries.Count);
                    for (int i = validEntries.Count - 1; i >= validEntries.Count - take && i >= 0; i--)
                    {
                        var r = validEntries[i];
                        string cid = r.ContainsKey("conversationId") && r["conversationId"] != null ? Convert.ToString(r["conversationId"]) : "";
                        string shortId = cid.Length > 6 ? cid.Substring(0, 6) : cid;
                        string title = r.ContainsKey("taskTitle") && r["taskTitle"] != null ? Convert.ToString(r["taskTitle"]).Trim() : "";
                        string bSrc = r.ContainsKey("baselineSource") && r["baselineSource"] != null ? Convert.ToString(r["baselineSource"]) : "unstructured";
                        if (string.IsNullOrEmpty(title))
                        {
                            long tsRow = r.ContainsKey("timestampMs") && r["timestampMs"] != null ? Convert.ToInt64(r["timestampMs"]) : 0L;
                            string timeTag = tsRow > 0L ? DateTimeOffset.FromUnixTimeMilliseconds(tsRow).ToLocalTime().ToString("HH:mm") : "";
                            string srcLabel = bSrc == "steps" ? "多步开发任务" : (bSrc == "explicit_target" ? "目标锚定长任务" : (bSrc == "code_build" ? "代码构建任务" : "思考规划任务"));
                            title = (!string.IsNullOrEmpty(timeTag) ? (timeTag + " · ") : "") + srcLabel;
                        }
                        double initM = r.ContainsKey("initialMidSec") && r["initialMidSec"] != null ? Convert.ToDouble(r["initialMidSec"]) : 0.0;
                        double actS = r.ContainsKey("actualTotalSec") && r["actualTotalSec"] != null ? Convert.ToDouble(r["actualTotalSec"]) : 0.0;
                        double acc = (initM > 0.0 && actS > 0.0)
                            ? Math.Round((Math.Min(initM, actS) / Math.Max(initM, actS)) * 100.0, 1)
                            : 85.0;

                        recent.Add(new Dictionary<string, object>
                        {
                            { "timestampMs", r.ContainsKey("timestampMs") ? r["timestampMs"] : 0L },
                            { "conversationId", cid },
                            { "shortId", shortId },
                            { "taskTitle", title },
                            { "baselineSource", bSrc },
                            { "initialMidSec", r.ContainsKey("initialMidSec") ? r["initialMidSec"] : 0 },
                            { "initialTotalMinSec", r.ContainsKey("initialTotalMinSec") ? r["initialTotalMinSec"] : 0 },
                            { "initialTotalMaxSec", r.ContainsKey("initialTotalMaxSec") ? r["initialTotalMaxSec"] : 0 },
                            { "actualTotalSec", r.ContainsKey("actualTotalSec") ? r["actualTotalSec"] : 0 },
                            { "accuracyPct", acc },
                            { "withinRange", r.ContainsKey("withinBaselineRange") && r["withinBaselineRange"] != null && Convert.ToBoolean(r["withinBaselineRange"]) },
                            { "modelName", r.ContainsKey("modelName") ? r["modelName"] : "auto" }
                        });
                    }
                }
                catch { }
            }

            return new Dictionary<string, object>
            {
                { "totalSamples", totalSamples },
                { "learnedBuckets", learnedBuckets },
                { "avgAccuracyPct", accCount > 0 ? Math.Round(sumAcc / accCount, 1) : 0.0 },
                { "recent", recent }
            };
        }

        private static Dictionary<string, object> LoadLatestOrSpecificState(string dataDir, string requestedId, ArrayList concurrentTasks, JavaScriptSerializer serializer)
        {
            string convId = ResolveActiveConversationId(dataDir, requestedId, serializer);
            // If no explicit conversationId was requested and _latest points to an already-finished session while another session is actively running, prefer the active session!
            if (string.IsNullOrWhiteSpace(requestedId) && concurrentTasks != null && concurrentTasks.Count > 0)
            {
                bool latestIsActive = false;
                string firstActiveCid = "";
                foreach (object item in concurrentTasks)
                {
                    var t = item as Dictionary<string, object>;
                    if (t == null) continue;
                    bool act = t.ContainsKey("isActive") && t["isActive"] != null && Convert.ToBoolean(t["isActive"]);
                    string cid = t.ContainsKey("conversationId") ? Convert.ToString(t["conversationId"]) : "";
                    if (act && string.IsNullOrEmpty(firstActiveCid)) firstActiveCid = cid;
                    if (cid == convId && act) latestIsActive = true;
                }
                if (!latestIsActive && !string.IsNullOrEmpty(firstActiveCid))
                {
                    convId = firstActiveCid;
                }
            }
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
            // and immediately appends a step with "status":"CANCELED" as the last line of brain/<convId>/.system_generated/logs/transcript.jsonl!
            string status = state.ContainsKey("status") && state["status"] != null ? Convert.ToString(state["status"]) : "";
            if (status != "running" && status != "retrying") return;

            long updatedAt = state.ContainsKey("updatedAtMs") && state["updatedAtMs"] != null ? Convert.ToInt64(state["updatedAtMs"]) : 0L;
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (updatedAt <= 0L) return;

            try
            {
                string customAgyDir = Environment.GetEnvironmentVariable("AGY_SUMMARY_DIR");
                string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                string agyDir = !string.IsNullOrWhiteSpace(customAgyDir) ? customAgyDir : Path.Combine(userProfile, ".gemini", "antigravity");
                string transcriptPath = Path.Combine(agyDir, "brain", convId, ".system_generated", "logs", "transcript.jsonl");

                if (IsTranscriptLastStepCanceled(transcriptPath))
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
                    state["currentActivity"] = "已停止 (检测到用户手动取消)";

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

        private static bool IsTranscriptLastStepCanceled(string transcriptFile)
        {
            if (string.IsNullOrEmpty(transcriptFile) || !File.Exists(transcriptFile)) return false;
            try
            {
                using (var fs = new FileStream(transcriptFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    long len = fs.Length;
                    if (len <= 0L) return false;
                    int readBytes = (int)Math.Min(len, 65536L);
                    if (len > readBytes) fs.Seek(len - readBytes, SeekOrigin.Begin);
                    byte[] buf = new byte[readBytes];
                    int n = fs.Read(buf, 0, readBytes);
                    string tail = Encoding.UTF8.GetString(buf, 0, n);
                    string[] lines = tail.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                    if (lines.Length == 0) return false;
                    string lastLine = lines[lines.Length - 1];
                    return lastLine.IndexOf("\"status\":\"CANCELED\"", StringComparison.Ordinal) >= 0
                        || lastLine.IndexOf("\"status\": \"CANCELED\"", StringComparison.Ordinal) >= 0;
                }
            }
            catch
            {
                return false;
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
                int savedTotalPoint = Math.Max(15, prevSnapElapsed + oldRemPoint);

                bool hasExplicitSteps = false;
                if (stageList != null && stageList.Count > 0)
                {
                    var s0 = stageList[0] as Dictionary<string, object>;
                    if (s0 != null && (!s0.ContainsKey("isAutoStage") || !Convert.ToBoolean(s0["isAutoStage"])))
                        hasExplicitSteps = true;
                }
                bool creationIntent = state.ContainsKey("hasCreationIntent") && state["hasCreationIntent"] != null && Convert.ToBoolean(state["hasCreationIntent"]);
                long editsCnt = state.ContainsKey("editsCount") && state["editsCount"] != null ? Convert.ToInt64(state["editsCount"]) : 0L;
                long heavyCnt = state.ContainsKey("heavyCallsCount") && state["heavyCallsCount"] != null ? Convert.ToInt64(state["heavyCallsCount"]) : 0L;
                bool awaitingDeliverable = expTarget == 0L && !hasExplicitSteps && (
                    (eta.ContainsKey("awaitingDeliverable") && eta["awaitingDeliverable"] != null && Convert.ToBoolean(eta["awaitingDeliverable"]))
                    || (creationIntent && editsCnt == 0L && heavyCnt == 0L)
                );

                // Pareto / Lomax heavy-tail survival estimator for long unhooked LLM generation streams (e.g. 80-260s SVG/code streaming)
                double diffRem = (double)oldRemPoint - (double)deltaElapsedSec;
                double tauRem = Math.Max(1.5, oldRemPoint * 0.085);
                double softRem = 0.5 * (diffRem + Math.Sqrt(diffRem * diffRem + 4.0 * tauRem * tauRem));
                double overrunStart = oldRemPoint * 0.68;
                double tailSlope = expTarget > 0L ? 0.12 : 0.55;
                double tailRem = deltaElapsedSec > overrunStart ? (deltaElapsedSec - overrunStart) * tailSlope : 0.0;
                double rawLiveRem = softRem + tailRem;
                if (awaitingDeliverable)
                {
                    double postWriteReserve = deltaElapsedSec > 25 ? (Math.Max(18.0, deltaElapsedSec * 0.42) + 20.0) : 22.0;
                    if (postWriteReserve > rawLiveRem) rawLiveRem = postWriteReserve;
                }
                int liveRemPoint = (int)Math.Max(2, Math.Round(rawLiveRem));

                bool longStreamOverrun = expTarget == 0L && (deltaElapsedSec > 42 || liveElapsedSec > (int)(savedTotalPoint * 1.15));
                int oldHalfSpan = Math.Max(2, (oldRemMax - oldRemMin) / 2);
                int halfLow = longStreamOverrun ? Math.Max(oldHalfSpan, (int)Math.Round(liveRemPoint * 0.22)) : oldHalfSpan;
                int halfHigh = longStreamOverrun ? Math.Max(oldHalfSpan + 5, (int)Math.Round(liveRemPoint * 0.35)) : oldHalfSpan;
                int liveRemMin = Math.Max(1, liveRemPoint - halfLow);
                int liveRemMax = Math.Max(liveRemMin + 2, liveRemPoint + halfHigh);

                int liveTotalPoint = liveElapsedSec + liveRemPoint;
                int prevPct = eta.ContainsKey("progressPercent") ? Convert.ToInt32(eta["progressPercent"]) : 2;
                int timePct = liveTotalPoint > 0
                    ? (int)Math.Round((liveElapsedSec / (double)liveTotalPoint) * 100.0)
                    : prevPct;
                int livePct = timePct;

                int maxCap = awaitingDeliverable ? 68 : (longStreamOverrun && !hasExplicitSteps ? 88 : 96);
                if (hasExplicitSteps && expTarget == 0L)
                {
                    int stepPct = eta.ContainsKey("stepProgressPercent") ? Convert.ToInt32(eta["stepProgressPercent"]) : timePct;
                    int doneSt = eta.ContainsKey("doneSteps") ? Convert.ToInt32(eta["doneSteps"]) : 0;
                    int totSt = eta.ContainsKey("totalSteps") ? Convert.ToInt32(eta["totalSteps"]) : 0;
                    livePct = (int)Math.Round(0.60 * timePct + 0.40 * stepPct);
                    if (totSt >= 2 && doneSt < totSt)
                    {
                        int countCap = (int)Math.Round(((doneSt + 0.90) / (double)totSt) * 100.0);
                        maxCap = Math.Min(95, Math.Max(countCap, stepPct + 8));
                    }
                }

                // Deliverable-gated progress cap: never jump to 91% before first file/artifact is written!
                if (awaitingDeliverable && livePct > 56)
                {
                    livePct = Math.Min(68, 56 + (int)Math.Round(12.0 * (1.0 - Math.Exp(-(livePct - 56) / 22.0))));
                }
                else if (longStreamOverrun && !hasExplicitSteps && livePct > 82)
                {
                    livePct = Math.Min(88, 82 + (int)Math.Round(6.0 * (1.0 - Math.Exp(-(livePct - 82) / 14.0))));
                }
                livePct = Math.Max(2, Math.Min(maxCap, livePct));
                // Bounded smoothing: never allow a stale pre-plan 94% to override true arithmetic progress by more than +6%!
                if (livePct < prevPct && prevPct <= livePct + 6 && prevPct < maxCap)
                {
                    livePct = prevPct;
                }
                int filled = Math.Max(0, Math.Min(16, (int)Math.Round((livePct / 100.0) * 16)));
                string liveBar = new string('\u2588', filled) + new string('\u2591', 16 - filled);

                if (status == "retrying")
                {
                    eta["confidence"] = "low";
                    eta["confidenceReason"] = "重试动态修正";
                }
                else if (longStreamOverrun)
                {
                    eta["confidence"] = (deltaElapsedSec > 48 || liveElapsedSec > (int)(savedTotalPoint * 1.28)) ? "low" : "medium";
                    eta["confidenceReason"] = deltaElapsedSec > 42 ? "长思考生成中" : "超时动态重估";
                }

                eta["heavyTailApplied"] = true;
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
