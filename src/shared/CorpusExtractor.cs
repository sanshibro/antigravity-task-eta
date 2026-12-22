using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace AntigravityTaskEta
{
    // Leak-Free Historical Trajectory Corpus Builder & Chronological / Conversation-Isolated Evaluator (P1-1 & P1-3)
    public static class CorpusExtractor
    {
        private static readonly Regex CompletedAtRegex = new Regex(
            @"Completed At:\s*([0-9T:\-\+\.Z]+)",
            RegexOptions.Compiled);

        private sealed class SyntheticEvent
        {
            public long OffsetMs;
            public string Kind; // PreInvocation, PreToolUse, PostToolUse
            public string ToolName;
            public bool IsError;
            public bool HasSteps;
            public int DoneSteps;
            public int TotalSteps;
            public string SkillWf;
        }

        public static Dictionary<string, object> BuildAndSaveCorpus(
            string brainRootDir,
            string dataDir,
            JavaScriptSerializer serializer)
        {
            var allMissions = ExtractAllMissionsFromTranscripts(brainRootDir, serializer);
            allMissions.Sort((a, b) => SurvivalEtaEngine.GetLong(a, "tsMs", 0L).CompareTo(SurvivalEtaEngine.GetLong(b, "tsMs", 0L)));

            int validClean = 0, ambiguousIdle = 0, withErrorsRecovered = 0, over180Stream = 0, over1500Total = 0;
            for (int i = 0; i < allMissions.Count; i++)
            {
                var m = allMissions[i];
                if (SurvivalEtaEngine.GetBool(m, "ambiguousIdle", false))
                {
                    ambiguousIdle++;
                    continue;
                }
                validClean++;
                if (SurvivalEtaEngine.GetInt(m, "totalErrors", 0) > 0) withErrorsRecovered++;
                if (SurvivalEtaEngine.GetInt(m, "maxSingleGapSec", 0) > 180) over180Stream++;
                if (SurvivalEtaEngine.GetInt(m, "actualSec", 0) > 1500) over1500Total++;
            }

            var root = new Dictionary<string, object>
            {
                { "engineVersion", AtomicFileStore.EngineVersion },
                { "generatedAtUtc", DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ") },
                { "totalSegmentedMissions", allMissions.Count },
                { "validCleanMissions", validClean },
                { "ambiguousIdleMissions", ambiguousIdle },
                { "recoveredErrorMissions", withErrorsRecovered },
                { "longSingleTurnOver180sMissions", over180Stream },
                { "ultraLongOver1500sMissions", over1500Total },
                { "missions", new ArrayList(allMissions) }
            };

            if (!string.IsNullOrWhiteSpace(dataDir))
            {
                string histDir = Path.Combine(dataDir, "history");
                Directory.CreateDirectory(histDir);
                string corpusPath = Path.Combine(histDir, "survival_corpus.json");
                AtomicFileStore.WriteJsonAtomic(corpusPath, root, serializer);
            }

            return root;
        }

        public static List<Dictionary<string, object>> ExtractAllMissionsFromTranscripts(
            string brainRootDir,
            JavaScriptSerializer serializer)
        {
            var missions = new List<Dictionary<string, object>>();
            if (string.IsNullOrWhiteSpace(brainRootDir) || !Directory.Exists(brainRootDir))
                return missions;

            string[] convDirs;
            try { convDirs = Directory.GetDirectories(brainRootDir); }
            catch { return missions; }

            for (int d = 0; d < convDirs.Length; d++)
            {
                string convDir = convDirs[d];
                string convId = Path.GetFileName(convDir);
                string tp = Path.Combine(convDir, ".system_generated", "logs", "transcript.jsonl");
                if (!File.Exists(tp)) continue;

                var rows = ReadAllTranscriptRowsSafe(tp, serializer);
                if (rows.Count < 2) continue;

                string convHash = HashShort(convId);
                var userIndices = new List<int>();
                for (int i = 0; i < rows.Count; i++)
                {
                    if (SurvivalEtaEngine.GetStr(rows[i], "type", "") == "USER_INPUT")
                        userIndices.Add(i);
                }

                for (int u = 0; u < userIndices.Count; u++)
                {
                    int sIdx = userIndices[u];
                    int eIdx = (u + 1 < userIndices.Count) ? (userIndices[u + 1] - 1) : (rows.Count - 1);
                    if (eIdx <= sIdx) continue;

                    var rec = TryExtractSingleMission(rows, sIdx, eIdx, convHash, serializer);
                    if (rec != null) missions.Add(rec);
                }
            }
            return missions;
        }

        private static List<Dictionary<string, object>> ReadAllTranscriptRowsSafe(string path, JavaScriptSerializer serializer)
        {
            var rows = new List<Dictionary<string, object>>();
            try
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var sr = new StreamReader(fs, Encoding.UTF8))
                {
                    string line;
                    while ((line = sr.ReadLine()) != null)
                    {
                        if (string.IsNullOrWhiteSpace(line)) continue;
                        try
                        {
                            var d = serializer.Deserialize<Dictionary<string, object>>(line);
                            if (d != null) rows.Add(d);
                        }
                        catch { }
                    }
                }
            }
            catch { }
            return rows;
        }

        private static Dictionary<string, object> TryExtractSingleMission(
            List<Dictionary<string, object>> rows,
            int sIdx,
            int eIdx,
            string convHash,
            JavaScriptSerializer serializer)
        {
            // Check terminal condition: must have at least 1 PLANNER_RESPONSE, NO CANCELED anywhere in segment,
            // and final PLANNER_RESPONSE must be DONE with 0 tool_calls (retaining mid-mission tool ERRORs that recovered!).
            var uRow = rows[sIdx];
            long tStartMs = TranscriptTailReader.ParseIsoMs(SurvivalEtaEngine.GetStr(uRow, "created_at", ""));
            if (tStartMs <= 0L) return null;

            int lastPlannerIdx = -1;
            for (int k = sIdx + 1; k <= eIdx; k++)
            {
                string st = SurvivalEtaEngine.GetStr(rows[k], "status", "");
                if (string.Equals(st, "CANCELED", StringComparison.OrdinalIgnoreCase))
                    return null;
                if (SurvivalEtaEngine.GetStr(rows[k], "type", "") == "PLANNER_RESPONSE")
                    lastPlannerIdx = k;
            }
            if (lastPlannerIdx < 0) return null;

            var finalPlanner = rows[lastPlannerIdx];
            if (!string.Equals(SurvivalEtaEngine.GetStr(finalPlanner, "status", ""), "DONE", StringComparison.OrdinalIgnoreCase))
                return null;
            if (finalPlanner.ContainsKey("tool_calls") && finalPlanner["tool_calls"] is ArrayList && ((ArrayList)finalPlanner["tool_calls"]).Count > 0)
                return null;

            // Single-turn prompt & attachment inspection (NO leakage from earlier turns in summary!)
            string rawContent = SurvivalEtaEngine.GetStr(uRow, "content", "");
            bool hasMediaArr = uRow.ContainsKey("media") && uRow["media"] is ArrayList && ((ArrayList)uRow["media"]).Count > 0;
            bool hasAtt, hasHeavy;
            TranscriptTailReader.DetectCitedAttachmentsInSingleTurn(rawContent, hasMediaArr, out hasAtt, out hasHeavy);
            string cleanPrompt = ExplicitTargetParser.ExtractUserRequestOnly(rawContent);

            int sustainedTargetSec, mediaSec;
            ExplicitTargetParser.ParsePromptDurations(cleanPrompt, out sustainedTargetSec, out mediaSec);
            if (sustainedTargetSec >= 900)
            {
                // Exclude explicit 15m-60m soak-test timer waits from natural agent task corpus
                return null;
            }

            string modelName = "gemini-4-carbon-high";
            var events = new List<SyntheticEvent>();
            long subtractedHumanWaitMs = 0L;
            bool ambiguousIdle = false;
            int maxSingleGapSec = 0;
            int totalErrors = 0;
            int totalWorkTools = 0;
            long prevTurnEndWall = tStartMs;
            bool seenFirstPlanner = false;

            for (int k = sIdx + 1; k <= lastPlannerIdx; k++)
            {
                var cur = rows[k];
                string ty = SurvivalEtaEngine.GetStr(cur, "type", "");
                if (ty != "PLANNER_RESPONSE") continue;

                string mStr = SurvivalEtaEngine.GetStr(cur, "model", "");
                if (!string.IsNullOrEmpty(mStr)) modelName = mStr;

                long invStartWall = TranscriptTailReader.ParseIsoMs(SurvivalEtaEngine.GetStr(cur, "created_at", ""));
                if (invStartWall < tStartMs) invStartWall = tStartMs;

                if (!seenFirstPlanner)
                {
                    seenFirstPlanner = true;
                    // If USER_INPUT was queued while an earlier turn ran (>120s before first PLANNER_RESPONSE), anchor mission start at first invocation!
                    if (invStartWall - tStartMs > 120000L)
                    {
                        tStartMs = invStartWall;
                    }
                    prevTurnEndWall = invStartWall;
                }
                else if (invStartWall > prevTurnEndWall)
                {
                    int interTurnGapSec = (int)((invStartWall - prevTurnEndWall) / 1000L);
                    if (interTurnGapSec > maxSingleGapSec) maxSingleGapSec = interTurnGapSec;
                    // Unexplained >600s inter-turn silent gap (restart, sleep, or paused session) -> flag ambiguousIdle!
                    if (interTurnGapSec > 600) ambiguousIdle = true;
                }

                long invOffsetMs = Math.Max(0L, invStartWall - tStartMs - subtractedHumanWaitMs);
                events.Add(new SyntheticEvent { OffsetMs = invOffsetMs, Kind = "PreInvocation" });

                var tcs = cur.ContainsKey("tool_calls") ? cur["tool_calls"] as ArrayList : null;
                if (tcs == null || tcs.Count == 0)
                {
                    prevTurnEndWall = Math.Max(prevTurnEndWall, invStartWall);
                    continue;
                }

                // Determine exact timestamp when LLM finished emitting tool_calls (first GENERIC result created_at!)
                long preToolWall = invStartWall;
                int gStart = k + 1;
                int gEnd = k;
                while (gEnd + 1 <= lastPlannerIdx && SurvivalEtaEngine.GetStr(rows[gEnd + 1], "type", "") != "PLANNER_RESPONSE")
                {
                    gEnd++;
                }
                if (gStart <= gEnd)
                {
                    long firstGenCreated = TranscriptTailReader.ParseIsoMs(SurvivalEtaEngine.GetStr(rows[gStart], "created_at", ""));
                    if (firstGenCreated >= invStartWall) preToolWall = firstGenCreated;
                }

                int llmGapSec = (int)((preToolWall - invStartWall) / 1000L);
                if (llmGapSec > maxSingleGapSec) maxSingleGapSec = llmGapSec;
                if (llmGapSec > 600) ambiguousIdle = true;

                long preToolOffsetMs = Math.Max(invOffsetMs, preToolWall - tStartMs - subtractedHumanWaitMs);

                for (int tcIdx = 0; tcIdx < tcs.Count; tcIdx++)
                {
                    var tc = tcs[tcIdx] as Dictionary<string, object>;
                    if (tc == null) continue;
                    string tName = SurvivalEtaEngine.GetStr(tc, "name", "unknown_tool");
                    var tArgs = tc.ContainsKey("args") ? tc["args"] as Dictionary<string, object> : null;

                    int doneSt = 0, totSt = 0;
                    bool hasSt = false;
                    if (tName == "update_steps" && tArgs != null)
                    {
                        hasSt = TryCountStepsInTranscriptArgs(tArgs, serializer, out doneSt, out totSt);
                    }
                    string wf = DetectSkillWfFromTranscriptArgs(tName, tArgs);

                    events.Add(new SyntheticEvent
                    {
                        OffsetMs = preToolOffsetMs,
                        Kind = "PreToolUse",
                        ToolName = tName,
                        HasSteps = hasSt,
                        DoneSteps = doneSt,
                        TotalSteps = totSt,
                        SkillWf = wf
                    });

                    // Match corresponding GENERIC tool result row if present
                    int genRowIdx = gStart + tcIdx;
                    long postToolWall = preToolWall + 500L;
                    bool isErr = false;
                    if (genRowIdx <= gEnd)
                    {
                        var genRow = rows[genRowIdx];
                        string genSt = SurvivalEtaEngine.GetStr(genRow, "status", "DONE");
                        int exitCode = SurvivalEtaEngine.GetInt(genRow, "exit_code", 0);
                        string genContent = SurvivalEtaEngine.GetStr(genRow, "content", "");
                        if (string.Equals(genSt, "ERROR", StringComparison.OrdinalIgnoreCase) || exitCode != 0)
                            isErr = true;

                        long compWall = ParseCompletedAtMs(genContent);
                        if (compWall >= preToolWall) postToolWall = compWall;
                        else if (gEnd + 1 <= lastPlannerIdx)
                        {
                            long nextPlanWall = TranscriptTailReader.ParseIsoMs(SurvivalEtaEngine.GetStr(rows[gEnd + 1], "created_at", ""));
                            if (nextPlanWall >= preToolWall) postToolWall = nextPlanWall;
                        }
                    }

                    long toolDurMs = Math.Max(0L, postToolWall - preToolWall);
                    if (tName == "ask_question")
                    {
                        // Subtract human confirmation wait time during ask_question!
                        subtractedHumanWaitMs += toolDurMs;
                        postToolWall = preToolWall;
                    }
                    else
                    {
                        int toolGapSec = (int)(toolDurMs / 1000L);
                        if (toolGapSec > maxSingleGapSec) maxSingleGapSec = toolGapSec;
                        if (toolGapSec > 600 && tName != "schedule") ambiguousIdle = true;
                    }

                    if (isErr) totalErrors++;
                    if (!SurvivalEtaEngine.IsMetaTool(tName)) totalWorkTools++;

                    long postOffsetMs = Math.Max(preToolOffsetMs, postToolWall - tStartMs - subtractedHumanWaitMs);
                    if (postToolWall > prevTurnEndWall) prevTurnEndWall = postToolWall;
                    events.Add(new SyntheticEvent
                    {
                        OffsetMs = postOffsetMs,
                        Kind = "PostToolUse",
                        ToolName = tName,
                        IsError = isErr
                    });
                }
            }

            // Final response streaming duration after finalPlanner.created_at
            long finalPlanWall = TranscriptTailReader.ParseIsoMs(SurvivalEtaEngine.GetStr(finalPlanner, "created_at", ""));
            long preFinalActiveMs = Math.Max(0L, finalPlanWall - tStartMs - subtractedHumanWaitMs);
            int finalOutTokens = SurvivalEtaEngine.GetInt(finalPlanner, "output_tokens", 0);
            string finalThink = SurvivalEtaEngine.GetStr(finalPlanner, "thinking", "");
            string finalText = SurvivalEtaEngine.GetStr(finalPlanner, "content", "");
            int approxTok = finalOutTokens > 0 ? finalOutTokens : Math.Max(80, (finalThink.Length + finalText.Length) / 3);
            // Realistic streaming duration without artificial 42s cap on 15k+ token single-turn outputs; bounded by next user turn if immediate
            double estFinalStreamSec = Math.Max(3.0, Math.Min(240.0, 2.5 + approxTok * 0.022));
            if (eIdx + 1 < rows.Count)
            {
                long nextUserWall = TranscriptTailReader.ParseIsoMs(SurvivalEtaEngine.GetStr(rows[eIdx + 1], "created_at", ""));
                if (nextUserWall > finalPlanWall)
                {
                    double wallCeiling = (nextUserWall - finalPlanWall) / 1000.0;
                    if (wallCeiling >= 2.0 && wallCeiling < estFinalStreamSec)
                        estFinalStreamSec = wallCeiling;
                }
            }

            int actualSec = Math.Max(4, (int)Math.Round((preFinalActiveMs / 1000.0) + estFinalStreamSec));
            string modelTier = SurvivalEtaEngine.ClassifyModelTier(modelName);
            string intent = SurvivalEtaEngine.ClassifyPromptIntentAtT0(cleanPrompt, hasAtt, hasHeavy);

            events.Sort((a, b) => a.OffsetMs.CompareTo(b.OffsetMs));

            var rec = new Dictionary<string, object>
            {
                { "convHash", convHash },
                { "tsMs", tStartMs },
                { "modelName", modelName },
                { "modelTier", modelTier },
                { "intent", intent },
                { "promptLen", cleanPrompt.Length },
                { "hasAtt", hasAtt },
                { "hasHeavy", hasHeavy },
                { "actualSec", actualSec },
                { "totalWorkTools", totalWorkTools },
                { "totalErrors", totalErrors },
                { "maxSingleGapSec", maxSingleGapSec },
                { "humanWaitSec", (int)Math.Round(subtractedHumanWaitMs / 1000.0) },
                { "ambiguousIdle", ambiguousIdle },
                { "isBootstrap", false }
            };

            // Populate strictly causal features at checkpoints t = 15, 30, 45, 90 (ONLY events with OffsetMs <= cp * 1000!)
            int[] cps = { 15, 30, 45, 90 };
            for (int c = 0; c < cps.Length; c++)
            {
                int cp = cps[c];
                string suf = cp.ToString(CultureInfo.InvariantCulture);
                PopulateCausalCheckpointFeatures(rec, events, cp, suf);
            }

            return rec;
        }

        private static void PopulateCausalCheckpointFeatures(
            Dictionary<string, object> rec,
            List<SyntheticEvent> events,
            int cpSec,
            string suf)
        {
            long cutoffMs = cpSec * 1000L;
            int inv = 0, startedTools = 0, tools = 0, errs = 0, consecErr = 0, edits = 0, cmdsAfter = 0, probes = 0;
            bool hasSteps = false;
            int doneSt = 0, totSt = 0;
            string skillWf = "";
            long lastEvtMs = 0L;
            bool openSeg = true;

            for (int i = 0; i < events.Count; i++)
            {
                var ev = events[i];
                if (ev.OffsetMs > cutoffMs) break;
                lastEvtMs = ev.OffsetMs;
                if (ev.Kind == "PreInvocation")
                {
                    inv++;
                    openSeg = true;
                }
                else if (ev.Kind == "PreToolUse")
                {
                    openSeg = true;
                    if (!SurvivalEtaEngine.IsMetaTool(ev.ToolName)) startedTools++;
                    if (ev.HasSteps)
                    {
                        hasSteps = true;
                        doneSt = ev.DoneSteps;
                        totSt = ev.TotalSteps;
                    }
                    if (!string.IsNullOrEmpty(ev.SkillWf)) skillWf = ev.SkillWf;
                }
                else if (ev.Kind == "PostToolUse")
                {
                    openSeg = false;
                    if (!SurvivalEtaEngine.IsMetaTool(ev.ToolName))
                    {
                        tools++;
                        if (ev.ToolName == "edit_file" || ev.ToolName == "write_file")
                        {
                            edits++;
                            cmdsAfter = 0;
                        }
                        else if (ev.ToolName == "run_command")
                        {
                            if (edits == 0) probes++;
                            else if (!ev.IsError) cmdsAfter++;
                        }
                        else if (ev.ToolName == "read_file" || ev.ToolName == "search_web")
                        {
                            if (edits == 0) probes++;
                        }
                    }
                    if (ev.IsError) { errs++; consecErr++; }
                    else consecErr = 0;
                }
            }

            int silentSec = openSeg ? Math.Max(0, (int)((cutoffMs - lastEvtMs) / 1000L)) : 0;
            rec["invAt" + suf] = inv;
            rec["startedToolsAt" + suf] = startedTools;
            rec["toolsAt" + suf] = tools;
            rec["errAt" + suf] = errs;
            rec["consecErrAt" + suf] = consecErr;
            rec["editsAt" + suf] = edits;
            rec["cmdsAfterAt" + suf] = cmdsAfter;
            rec["probesAt" + suf] = probes;
            rec["stepsAt" + suf] = hasSteps;
            rec["doneStepsAt" + suf] = doneSt;
            rec["totalStepsAt" + suf] = totSt;
            rec["silentAt" + suf] = silentSec;
            rec["skillWfAt" + suf] = skillWf;
        }

        // =====================================================================
        // P1-3 Chronological & Conversation-Isolated Evaluation + Wait-Decision KPIs
        // =====================================================================
        public static Dictionary<string, object> RunFullV2Evaluation(
            string brainRootDir,
            string dataDir,
            string outJsonPath,
            JavaScriptSerializer serializer)
        {
            var corpusMeta = BuildAndSaveCorpus(brainRootDir, dataDir, serializer);
            var rawArr = corpusMeta["missions"] as ArrayList;
            var cleanMissions = new List<Dictionary<string, object>>();
            if (rawArr != null)
            {
                for (int i = 0; i < rawArr.Count; i++)
                {
                    var m = rawArr[i] as Dictionary<string, object>;
                    if (m != null && !SurvivalEtaEngine.GetBool(m, "ambiguousIdle", false))
                        cleanMissions.Add(m);
                }
            }
            cleanMissions.Sort((a, b) => SurvivalEtaEngine.GetLong(a, "tsMs", 0L).CompareTo(SurvivalEtaEngine.GetLong(b, "tsMs", 0L)));

            // 1. Strict Chronological Split: first 70% train -> final 30% future unseen test!
            int n = cleanMissions.Count;
            int splitIdx = Math.Max(1, (int)Math.Round(n * 0.70));
            var chronoTrain = cleanMissions.GetRange(0, splitIdx);
            var chronoTest = splitIdx < n ? cleanMissions.GetRange(splitIdx, n - splitIdx) : new List<Dictionary<string, object>>();

            var chronoEvalV2 = EvaluateTestSet(chronoTest, (idx, m) => chronoTrain);

            // Legacy v0.6.0 baseline comparison on exact same chronological test set (t=0s static bucket prior + ±10% narrow band)
            var chronoLegacyBaseline = EvaluateLegacyBaseline(chronoTest);

            // 2. Conversation-Isolated 5-Fold Cross-Validation (zero same-conversation leakage between train and test!)
            var convFoldPredPools = new List<Dictionary<string, object>>[n];
            for (int i = 0; i < n; i++)
            {
                int testFold = StableFold(SurvivalEtaEngine.GetStr(cleanMissions[i], "convHash", "x"), 5);
                var trainFold = new List<Dictionary<string, object>>(n);
                for (int j = 0; j < n; j++)
                {
                    if (StableFold(SurvivalEtaEngine.GetStr(cleanMissions[j], "convHash", "x"), 5) != testFold)
                        trainFold.Add(cleanMissions[j]);
                }
                convFoldPredPools[i] = trainFold;
            }
            var groupIsolatedEvalV2 = EvaluateTestSet(cleanMissions, (idx, m) => convFoldPredPools[idx]);

            var report = new Dictionary<string, object>
            {
                { "engineVersion", AtomicFileStore.EngineVersion },
                { "evaluatedAtUtc", DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ") },
                {
                    "datasetSummary", new Dictionary<string, object>
                    {
                        { "totalSegmentedMissions", corpusMeta["totalSegmentedMissions"] },
                        { "validCleanMissions", corpusMeta["validCleanMissions"] },
                        { "ambiguousIdleFlagged", corpusMeta["ambiguousIdleMissions"] },
                        { "recoveredErrorMissionsRetained", corpusMeta["recoveredErrorMissions"] },
                        { "longSingleTurnOver180sRetained", corpusMeta["longSingleTurnOver180sMissions"] },
                        { "ultraLongOver1500sRetained", corpusMeta["ultraLongOver1500sMissions"] },
                        { "chronologicalTrainCount", chronoTrain.Count },
                        { "chronologicalTestCount", chronoTest.Count }
                    }
                },
                { "chronologicalHoldoutV2", chronoEvalV2 },
                { "chronologicalHoldoutLegacyBaseline", chronoLegacyBaseline },
                { "conversationIsolated5FoldV2", groupIsolatedEvalV2 }
            };

            if (!string.IsNullOrWhiteSpace(outJsonPath))
            {
                AtomicFileStore.WriteJsonAtomic(outJsonPath, report, serializer);
            }
            return report;
        }

        private static Dictionary<string, object> EvaluateTestSet(
            List<Dictionary<string, object>> testSet,
            Func<int, Dictionary<string, object>, List<Dictionary<string, object>>> getTrainPool)
        {
            int[] cps = SurvivalEtaEngine.StandardCheckpointsSec;
            var cpResults = new Dictionary<string, object>();

            // Per-mission aggregated metrics across active checkpoints + wait-decision metrics
            var missionAvgAbsErrs = new List<double>();
            int waitDecisionTotal = 0;
            int predictedShortCount = 0;      // predRem <= 120s
            int falseShortSevereCount = 0;    // predRem <= 120s AND actualRem >= 300s ("说剩<=2m，结果还要>=5m")
            int actualShortCount = 0;         // actualRem <= 120s
            int falseLongSevereCount = 0;     // actualRem <= 120s AND predRem >= 300s (反向错误)
            int predictedLongCount = 0;       // predRem >= 300s
            int predLongButActualShort = 0;   // predRem >= 300s AND actualRem <= 120s

            for (int c = 0; c < cps.Length; c++)
            {
                int cp = cps[c];
                var absErrs = new List<double>();
                var widths = new List<double>();
                int covered = 0;
                int earlyCompleted = 0;
                int cpPredShort = 0, cpFalseShort = 0, cpActualShort = 0, cpFalseLong = 0;

                for (int i = 0; i < testSet.Count; i++)
                {
                    var m = testSet[i];
                    int actTot = SurvivalEtaEngine.GetInt(m, "actualSec", 0);
                    if (actTot <= cp)
                    {
                        earlyCompleted++;
                        continue;
                    }

                    int trueRem = actTot - cp;
                    var snap = BuildSnapshotFromCorpusRecordAt(m, cp);
                    var pool = getTrainPool(i, m);
                    var pred = SurvivalEtaEngine.EvaluateCausalPrediction(snap, pool, null);

                    int predRem = SurvivalEtaEngine.GetInt(pred, "etaPointSec", 30);
                    int minRem = SurvivalEtaEngine.GetInt(pred, "etaMinSec", 10);
                    int maxRem = SurvivalEtaEngine.GetInt(pred, "etaMaxSec", 60);

                    absErrs.Add(Math.Abs(predRem - trueRem));
                    widths.Add(maxRem - minRem);
                    if (trueRem >= minRem && trueRem <= maxRem) covered++;

                    if (predRem <= 120)
                    {
                        cpPredShort++;
                        if (trueRem >= 300) cpFalseShort++;
                    }
                    if (trueRem <= 120)
                    {
                        cpActualShort++;
                        if (predRem >= 300) cpFalseLong++;
                    }

                    // Aggregate t=15s and t=45s (GPT's primary user decision window: 15~45s!) into Wait-Decision KPIs
                    if (cp == 15 || cp == 30 || cp == 45)
                    {
                        waitDecisionTotal++;
                        if (predRem <= 120)
                        {
                            predictedShortCount++;
                            if (trueRem >= 300) falseShortSevereCount++;
                        }
                        if (predRem >= 300)
                        {
                            predictedLongCount++;
                            if (trueRem <= 120) predLongButActualShort++;
                        }
                        if (trueRem <= 120)
                        {
                            actualShortCount++;
                            if (predRem >= 300) falseLongSevereCount++;
                        }
                    }
                }

                int activeN = absErrs.Count;
                cpResults["t" + cp + "s"] = new Dictionary<string, object>
                {
                    { "activeMissions", activeN },
                    { "completedEarlyCount", earlyCompleted },
                    { "medAeSec", Math.Round(Quantile(absErrs, 0.50), 1) },
                    { "p90AeSec", Math.Round(Quantile(absErrs, 0.90), 1) },
                    { "intervalCoveragePct", activeN > 0 ? Math.Round((covered * 100.0) / activeN, 1) : 0.0 },
                    { "medianIntervalWidthSec", Math.Round(Quantile(widths, 0.50), 1) },
                    { "predictedShortSharePct", activeN > 0 ? Math.Round((cpPredShort * 100.0) / activeN, 1) : 0.0 },
                    { "falseShortGivenPredShortPct", cpPredShort > 0 ? Math.Round((cpFalseShort * 100.0) / cpPredShort, 1) : 0.0 },
                    { "falseShortCount", cpFalseShort },
                    { "falseLongGivenActualShortPct", cpActualShort > 0 ? Math.Round((cpFalseLong * 100.0) / cpActualShort, 1) : 0.0 }
                };
            }

            // Per-mission averaged trajectory simulation (0s..actualSec at 5s steps):
            // measures per-mission mean checkpoint error, >90% progress bar dwell time, and upward revision count!
            var dwellOver90Secs = new List<double>();
            var upwardRevisions = new List<double>();

            for (int i = 0; i < testSet.Count; i++)
            {
                var m = testSet[i];
                int actTot = SurvivalEtaEngine.GetInt(m, "actualSec", 0);
                var pool = getTrainPool(i, m);

                double sumMissionErr = 0.0;
                int cntMissionCps = 0;
                for (int c = 0; c < cps.Length; c++)
                {
                    if (actTot <= cps[c]) break;
                    var snap = BuildSnapshotFromCorpusRecordAt(m, cps[c]);
                    var pred = SurvivalEtaEngine.EvaluateCausalPrediction(snap, pool, null);
                    sumMissionErr += Math.Abs(SurvivalEtaEngine.GetInt(pred, "etaPointSec", 30) - (actTot - cps[c]));
                    cntMissionCps++;
                }
                if (cntMissionCps > 0) missionAvgAbsErrs.Add(sumMissionErr / cntMissionCps);

                // Simulate trajectory every 5s for >90% dwell time and upward scope revisions
                int dwell90 = 0;
                int revCount = 0;
                int anchorTot = 0;
                for (int t = 0; t < actTot; t += 5)
                {
                    var snapT = BuildSnapshotFromCorpusRecordAt(m, t);
                    snapT["anchorTotalPointSec"] = anchorTot;
                    var predT = SurvivalEtaEngine.EvaluateCausalPrediction(snapT, pool, null);
                    int pctT = SurvivalEtaEngine.GetInt(predT, "progressPercent", 0);
                    int totT = SurvivalEtaEngine.GetInt(predT, "totalPointSec", 30);
                    if (t == 0) anchorTot = totT;
                    if (pctT >= 90) dwell90 += Math.Min(5, actTot - t);
                    if (anchorTot > 0 && totT >= (int)(anchorTot * 1.35) && (totT - anchorTot) >= 45)
                    {
                        revCount++;
                        anchorTot = totT;
                    }
                }
                dwellOver90Secs.Add(dwell90);
                upwardRevisions.Add(revCount);
            }

            return new Dictionary<string, object>
            {
                { "testMissionCount", testSet.Count },
                { "perMissionAveragedMedAeSec", Math.Round(Quantile(missionAvgAbsErrs, 0.50), 1) },
                { "perMissionAveragedP90AeSec", Math.Round(Quantile(missionAvgAbsErrs, 0.90), 1) },
                { "checkpoints", cpResults },
                {
                    "waitDecision15To45s", new Dictionary<string, object>
                    {
                        { "totalDecisionPoints", waitDecisionTotal },
                        { "predictedShortCount", predictedShortCount },
                        { "predictedShortSharePct", waitDecisionTotal > 0 ? Math.Round((predictedShortCount * 100.0) / waitDecisionTotal, 1) : 0.0 },
                        { "falseShortSevereCount", falseShortSevereCount },
                        { "falseShortGivenPredShortPct", predictedShortCount > 0 ? Math.Round((falseShortSevereCount * 100.0) / predictedShortCount, 1) : 0.0 },
                        { "falseShortOverallPct", waitDecisionTotal > 0 ? Math.Round((falseShortSevereCount * 100.0) / waitDecisionTotal, 1) : 0.0 },
                        { "falseLongSevereCount", falseLongSevereCount },
                        { "falseLongGivenActualShortPct", actualShortCount > 0 ? Math.Round((falseLongSevereCount * 100.0) / actualShortCount, 1) : 0.0 },
                        { "falseLongGivenPredLongPct", predictedLongCount > 0 ? Math.Round((predLongButActualShort * 100.0) / predictedLongCount, 1) : 0.0 }
                    }
                },
                {
                    "progressBarStability", new Dictionary<string, object>
                    {
                        { "medianDwellAbove90PctSec", Math.Round(Quantile(dwellOver90Secs, 0.50), 1) },
                        { "p90DwellAbove90PctSec", Math.Round(Quantile(dwellOver90Secs, 0.90), 1) },
                        { "meanUpwardScopeRevisions", upwardRevisions.Count > 0 ? Math.Round(Mean(upwardRevisions), 2) : 0.0 }
                    }
                }
            };
        }

        private static Dictionary<string, object> EvaluateLegacyBaseline(List<Dictionary<string, object>> testSet)
        {
            var absErrs15 = new List<double>();
            int covered15 = 0;
            int predShort15 = 0, falseShort15 = 0;

            for (int i = 0; i < testSet.Count; i++)
            {
                var m = testSet[i];
                int actTot = SurvivalEtaEngine.GetInt(m, "actualSec", 0);
                if (actTot <= 15) continue;
                int trueRem = actTot - 15;
                string intent = SurvivalEtaEngine.GetStr(m, "intent", "create_or_code");
                // Legacy v0.6.0 narrow static heuristic prior (±9% band)
                int legTot = intent == "short_query" ? 54 : (intent == "visual_svg" ? 148 : (intent == "inspect_or_ssh" ? 90 : 140));
                int legRem = Math.Max(5, legTot - 15);
                int legMin = Math.Max(1, (int)Math.Round(legRem * 0.91));
                int legMax = (int)Math.Round(legRem * 1.09);

                absErrs15.Add(Math.Abs(legRem - trueRem));
                if (trueRem >= legMin && trueRem <= legMax) covered15++;
                if (legRem <= 120)
                {
                    predShort15++;
                    if (trueRem >= 300) falseShort15++;
                }
            }
            int n15 = absErrs15.Count;
            return new Dictionary<string, object>
            {
                { "activeAt15s", n15 },
                { "t15sMedAeSec", Math.Round(Quantile(absErrs15, 0.50), 1) },
                { "t15sP90AeSec", Math.Round(Quantile(absErrs15, 0.90), 1) },
                { "t15sIntervalCoveragePct", n15 > 0 ? Math.Round((covered15 * 100.0) / n15, 1) : 0.0 },
                { "t15sPredictedShortSharePct", n15 > 0 ? Math.Round((predShort15 * 100.0) / n15, 1) : 0.0 },
                { "t15sFalseShortGivenPredShortPct", predShort15 > 0 ? Math.Round((falseShort15 * 100.0) / predShort15, 1) : 0.0 },
                { "t15sFalseShortCount", falseShort15 }
            };
        }

        private static Dictionary<string, object> BuildSnapshotFromCorpusRecordAt(Dictionary<string, object> m, int elapsedSec)
        {
            string suf = elapsedSec >= 90 ? "90" : (elapsedSec >= 45 ? "45" : (elapsedSec >= 30 ? "30" : "15"));
            bool postT0 = elapsedSec >= 15;
            int doneSt = postT0 ? SurvivalEtaEngine.GetInt(m, "doneStepsAt" + suf, 0) : 0;
            int totSt = postT0 ? SurvivalEtaEngine.GetInt(m, "totalStepsAt" + suf, 0) : 0;

            return new Dictionary<string, object>
            {
                { "elapsedSec", elapsedSec },
                { "status", "running" },
                { "modelName", SurvivalEtaEngine.GetStr(m, "modelName", "gemini-4-carbon-high") },
                { "lastUserInput", "" },
                { "hasCitedAttachment", SurvivalEtaEngine.GetBool(m, "hasAtt", false) },
                { "hasHeavyMedia", SurvivalEtaEngine.GetBool(m, "hasHeavy", false) },
                { "promptIntent", SurvivalEtaEngine.GetStr(m, "intent", "create_or_code") },
                { "explicitTargetSec", 0 },
                { "explicitTargetIsUpperBound", false },
                { "invocationCount", postT0 ? SurvivalEtaEngine.GetInt(m, "invAt" + suf, 1) : 1 },
                { "startedWorkToolCount", postT0 ? SurvivalEtaEngine.GetInt(m, "startedToolsAt" + suf, 0) : 0 },
                { "workToolCount", postT0 ? SurvivalEtaEngine.GetInt(m, "toolsAt" + suf, 0) : 0 },
                { "editsCount", postT0 ? SurvivalEtaEngine.GetInt(m, "editsAt" + suf, 0) : 0 },
                { "cmdsAfterEditCount", postT0 ? SurvivalEtaEngine.GetInt(m, "cmdsAfterAt" + suf, 0) : 0 },
                { "errorCount", postT0 ? SurvivalEtaEngine.GetInt(m, "errAt" + suf, 0) : 0 },
                { "consecutiveErrors", postT0 ? SurvivalEtaEngine.GetInt(m, "consecErrAt" + suf, 0) : 0 },
                { "searchProbeCount", postT0 ? SurvivalEtaEngine.GetInt(m, "probesAt" + suf, 0) : 0 },
                { "silentInFlightSec", postT0 ? SurvivalEtaEngine.GetInt(m, "silentAt" + suf, 0) : 0 },
                { "hasExplicitSteps", postT0 && SurvivalEtaEngine.GetBool(m, "stepsAt" + suf, false) },
                { "doneSteps", doneSt },
                { "totalSteps", totSt },
                { "stepWeightedDoneFrac", totSt > 0 ? ((doneSt + 0.35) / (double)totSt) : 0.0 },
                { "detectedSkillWorkflow", postT0 ? SurvivalEtaEngine.GetStr(m, "skillWfAt" + suf, "") : "" }
            };
        }

        private static long ParseCompletedAtMs(string content)
        {
            if (string.IsNullOrEmpty(content)) return 0L;
            int lim = Math.Min(content.Length, 220);
            Match m = CompletedAtRegex.Match(content.Substring(0, lim));
            if (!m.Success) return 0L;
            return TranscriptTailReader.ParseIsoMs(m.Groups[1].Value);
        }

        private static bool TryCountStepsInTranscriptArgs(Dictionary<string, object> args, JavaScriptSerializer serializer, out int doneSteps, out int totalSteps)
        {
            doneSteps = 0;
            totalSteps = 0;
            if (args == null || !args.ContainsKey("steps") || args["steps"] == null) return false;

            ArrayList arr = args["steps"] as ArrayList;
            if (arr == null)
            {
                string raw = Convert.ToString(args["steps"]).Trim();
                if (raw.StartsWith("\"") && raw.EndsWith("\""))
                {
                    try { raw = serializer.Deserialize<string>(raw); } catch { }
                }
                if (raw.StartsWith("["))
                {
                    try { arr = serializer.Deserialize<ArrayList>(raw); } catch { }
                }
            }
            if (arr == null || arr.Count < 2) return false;

            totalSteps = arr.Count;
            for (int i = 0; i < arr.Count; i++)
            {
                var d = arr[i] as Dictionary<string, object>;
                if (d == null) continue;
                string st = SurvivalEtaEngine.GetStr(d, "status", "pending");
                if (st == "done" || st == "skipped") doneSteps++;
            }
            return true;
        }

        private static string DetectSkillWfFromTranscriptArgs(string toolName, Dictionary<string, object> args)
        {
            if (toolName != "read_file" || args == null || !args.ContainsKey("Path") || args["Path"] == null)
                return "";
            string p = Convert.ToString(args["Path"]).ToLowerInvariant().Replace('\\', '/');
            if ((p.Contains("skill.md") || p.Contains("/skills/"))
                && TranscriptTailReader.ContainsAny(p, "generative_ui", "mcp-app-development", "/theme/", "canva", "figma"))
            {
                return "generative_visual";
            }
            return "";
        }

        private static string HashShort(string input)
        {
            using (var sha = SHA256.Create())
            {
                byte[] b = sha.ComputeHash(Encoding.UTF8.GetBytes(input ?? ""));
                var sb = new StringBuilder();
                for (int i = 0; i < 5; i++) sb.Append(b[i].ToString("x2"));
                return sb.ToString();
            }
        }

        private static int StableFold(string hashHex, int kFolds)
        {
            int acc = 0;
            for (int i = 0; i < hashHex.Length; i++) acc = (acc * 31 + hashHex[i]) & 0x7fffffff;
            return acc % Math.Max(1, kFolds);
        }

        private static double Quantile(List<double> vals, double q)
        {
            if (vals == null || vals.Count == 0) return 0.0;
            var copy = new List<double>(vals);
            copy.Sort();
            double pos = Math.Max(0.0, Math.Min(1.0, q)) * (copy.Count - 1);
            int lo = (int)Math.Floor(pos);
            int hi = (int)Math.Ceiling(pos);
            if (lo == hi) return copy[lo];
            return copy[lo] + (pos - lo) * (copy[hi] - copy[lo]);
        }

        private static double Mean(List<double> vals)
        {
            if (vals == null || vals.Count == 0) return 0.0;
            double s = 0.0;
            for (int i = 0; i < vals.Count; i++) s += vals[i];
            return s / vals.Count;
        }
    }
}
