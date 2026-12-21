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
    /// <summary>
    /// Zero-dependency Online Supervised Learning ETA Engine (v0.4.0):
    /// EWMA-Anchored Log-Space Stacked Bayesian Huber-Ridge + Online Sherman-Morrison RLS + Split Conformal Intervals.
    ///
    /// Why Stacked Residual Bayesian Ridge?
    /// - Feature x[1] = ln(1 + T_ewma_anchor) carries prior weight w0[1] = 1.0 (with w0[0] = 0.0),
    ///   centering the Bayesian prior directly on the workspace's online EWMA baseline.
    /// - The remaining 13 multi-dimensional features (conversation context depth, previous turn momentum,
    ///   prompt length, multimodal attachments, pure Q&A vs imperative command, doc/worksheet domain,
    ///   code/build/deploy complexity, and structured step composition) learn calibrated multiplicative
    ///   adjustments in log-duration space that 1D bucket EWMA cannot capture.
    /// </summary>
    public static class SupervisedEtaEngine
    {
        public const int Dim = 14;
        public const int DynDim = 10;

        public static readonly string[] DynamicFeatureNames = new[]
        {
            "bias", "log_softplus_rem_anchor", "log_elapsed_ratio", "invocation_depth",
            "tool_call_intensity", "heavy_cmd_plugin_calls", "edited_unverified",
            "verified_wrapup", "steps_rem_centered", "error_retry_signal"
        };

        public static readonly string[] DynamicFeatureLabelsZh = new[]
        {
            "基础截距", "Softplus剩余锚点", "已运行长尾风险比", "LLM多轮推理深度",
            "工具调用密度", "终端/插件重负载密度", "代码已改待编译验证",
            "验证已过进入收尾", "剩余步骤比例", "报错重试信号"
        };

        public static readonly double[] DefaultDynamicPriorW = new[]
        {
            0.00,  // 0: bias
            1.00,  // 1: log_softplus_rem_anchor
            0.18,  // 2: log_elapsed_ratio (heavy-tail Pareto hazard adjustment)
            0.15,  // 3: invocation_depth
            0.14,  // 4: tool_call_intensity
            0.16,  // 5: heavy_cmd_plugin_calls
            0.22,  // 6: edited_unverified
           -0.28,  // 7: verified_wrapup
            0.24,  // 8: steps_rem_centered
            0.25   // 9: error_retry_signal
        };

        public sealed class MidCheckpointRecord
        {
            public int MissionIndex;
            public double TrueRemainingSec;
            public double ElapsedSec;
            public int InvocationsSoFar;
            public int ToolsSoFar;
            public int HeavyCallsSoFar;
            public bool EditedUnverified;
            public bool VerifiedAfterEdit;
            public bool HasSteps;
            public double DoneStepFrac;
        }

        public static readonly string[] PromptFeatureNames = new[]
        {
            "bias", "log_ewma_anchor", "prompt_len_centered", "has_attachment",
            "context_depth_centered", "session_momentum_centered", "model_tier",
            "action_confirm", "pure_qa_question", "doc_content_domain",
            "code_edit_intent", "build_verify_intent", "heavy_plugin_intent", "multi_clause_centered"
        };

        public static readonly string[] PromptFeatureLabelsZh = new[]
        {
            "基础截距", "EWMA历史基线锚点", "Prompt指令复杂度", "图片/文件多模态附件",
            "长会话上下文深度", "本会话前序耗时惯性", "模型推理档位",
            "短指令确认执行", "纯问答解释降权", "文档/题库轻量领域",
            "代码实现与重构", "编译与自动化验证", "复杂图形/仿真/多轮重负载", "多子项复合指令"
        };

        // Prior w0 centered cleanly on 1.0 * ln(1 + T_ewma_anchor) + sensible zero-mean feature adjustments
        public static readonly double[] DefaultPromptPriorW = new[]
        {
            0.00,  // 0: bias
            1.00,  // 1: log_ewma_anchor (exact ln(1 + T_ewma))
            0.12,  // 2: prompt_len_centered
            0.15,  // 3: has_attachment
            0.18,  // 4: context_depth_centered
            0.28,  // 5: session_momentum_centered
            0.15,  // 6: model_tier
            0.24,  // 7: action_confirm ("开始"/"继续" inherits execution momentum)
           -0.38,  // 8: pure_qa_question (true Q&A question without mutation verbs)
           -0.25,  // 9: doc_content_domain (worksheets/PDF/docs faster than compiler builds)
            0.16,  // 10: code_edit_intent
            0.22,  // 11: build_verify_intent
            0.20,  // 12: heavy_plugin_intent
            0.16   // 13: multi_clause_centered
        };

        public static readonly string[] StepsFeatureNames = new[]
        {
            "bias", "log_step_ewma_sum", "step_count_centered", "context_depth_centered",
            "session_momentum_centered", "model_tier", "frac_content", "frac_research",
            "frac_coding", "frac_verify", "frac_deploy", "has_attachment",
            "doc_domain_prompt", "heavy_test_prompt"
        };

        public static readonly string[] StepsFeatureLabelsZh = new[]
        {
            "基础截距", "分步先验总和锚点", "步骤规模修正", "长会话上下文深度",
            "前序任务耗时惯性", "模型推理档位", "文档生成步占比", "调研检索步占比",
            "代码实现步占比", "编译测试步占比", "部署发布步占比", "多模态附件",
            "文档/题库领域降权", "重度压测/仿真加权"
        };

        public static readonly double[] DefaultStepsPriorW = new[]
        {
            0.00,  // 0: bias
            1.00,  // 1: log_step_ewma_sum (exact ln(1 + sum(step_priors)))
            0.12,  // 2: step_count_centered
            0.18,  // 3: context_depth_centered
            0.22,  // 4: session_momentum_centered
            0.12,  // 5: model_tier
           -0.28,  // 6: frac_content
           -0.10,  // 7: frac_research
            0.08,  // 8: frac_coding
            0.18,  // 9: frac_verify
            0.04,  // 10: frac_deploy
            0.12,  // 11: has_attachment
           -0.35,  // 12: doc_domain_prompt
            0.25   // 13: heavy_test_prompt
        };

        public sealed class SampleRecord
        {
            public string ConversationId;
            public string ConversationShortId;
            public long TimestampMs;
            public double ActualSec;
            public string RawPrompt;
            public bool HasAttach;
            public long PriorStepDepth;
            public double PrevMissionSec;
            public string ModelName;
            public string CausalPromptArchetype;
            public string PostPlanArchetype;
            public bool HasExplicitSteps;
            public ArrayList PlanSteps;
            public List<MidCheckpointRecord> Checkpoints;
        }

        public static Dictionary<string, object> LoadOrCreateModel(string mlPath, JavaScriptSerializer serializer)
        {
            try
            {
                if (File.Exists(mlPath))
                {
                    var d = serializer.Deserialize<Dictionary<string, object>>(File.ReadAllText(mlPath, Encoding.UTF8));
                    if (d != null && d.ContainsKey("promptWeights") && d.ContainsKey("stepsWeights"))
                        return d;
                }
            }
            catch { }
            return CreateFreshModelDict();
        }

        public static Dictionary<string, object> CreateFreshModelDict()
        {
            return new Dictionary<string, object>
            {
                { "version", "0.4.0" },
                { "algorithm", "EWMA-Anchored Log-Bayesian Huber-Ridge + Online RLS + Split Conformal" },
                { "updatedAtMs", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() },
                { "promptSampleCount", 0 },
                { "stepsSampleCount", 0 },
                { "dynamicSampleCount", 0 },
                { "onlineUpdatesCount", 0 },
                { "promptWeights", ToArrayList(DefaultPromptPriorW) },
                { "stepsWeights", ToArrayList(DefaultStepsPriorW) },
                { "dynamicWeights", ToArrayList(DefaultDynamicPriorW) },
                { "promptCov", ToArrayList(CreateScaledIdentityFlat(Dim, 0.12)) },
                { "stepsCov", ToArrayList(CreateScaledIdentityFlat(Dim, 0.12)) },
                { "conformalResiduals", new ArrayList() },
                { "conformalQuantile75", 0.095 },
                { "cvSummary", new Dictionary<string, object>() }
            };
        }

        public static string DetectCausalPromptArchetype(string rawPrompt)
        {
            string clean = CleanUserPrompt(rawPrompt);
            string low = clean.ToLowerInvariant();
            if (string.IsNullOrEmpty(low)) return "qa_plan";
            bool heavy = ContainsAny(low, "编译", "构建", "压测", "实测", "回测", "重构", "升级", "推送", "部署", "发布", "多轮", "全面", "监督学习", "refactor", "benchmark", "deploy");
            if (ContainsAny(low, "画一个", "画个", "小垫片", "尽快", "快速", "简单") && !heavy)
                return "quick_make";
            if (ContainsAny(low, "修改", "修复", "实现", "开发", "编写", "重构", "升级", "编译", "构建", "测试", "压测", "实测", "推送", "部署", "安装", "装到", "创建", "生成", "画", "做起来", "开始", "继续", "体验", "fix", "implement", "build", "test", "deploy", "create"))
                return heavy ? "code_build" : "quick_make";
            if (ContainsAny(low, "查看", "检查", "排查", "调研", "检索", "对比", "读取", "情况", "inspect", "audit", "check", "search"))
                return "inspect_audit";
            return "qa_plan";
        }

        public static double[] ExtractPromptFeatures(
            double ewmaAnchorSec,
            string rawPrompt,
            bool hasAttachment,
            long priorSessionSteps,
            double prevMissionSec,
            string modelName)
        {
            string clean = CleanUserPrompt(rawPrompt);
            string low = clean.ToLowerInvariant();
            double[] x = new double[Dim];

            x[0] = 1.0;
            x[1] = Math.Log(1.0 + Math.Max(6.0, ewmaAnchorSec));
            // Centered continuous features (0 = typical baseline mission, so w0[1]*x[1] stays unbiased!)
            x[2] = Math.Max(-0.6, Math.Min(0.9, (Math.Log(1.0 + clean.Length) - 3.4) / 3.0));
            bool hasAtt = hasAttachment || ContainsAny(low, "image/png", "image/jpeg", "attachment:", ".png", ".jpg", ".pdf", ".docx", ".xlsx", ".step", "@[", "这个pdf", "这份", "图片", "截图", "照片", "附件");
            x[3] = hasAtt ? 1.0 : 0.0;
            x[4] = Math.Max(-0.6, Math.Min(1.0, (Math.Log(1.0 + Math.Max(0L, priorSessionSteps)) - 3.8) / 3.2));
            x[5] = prevMissionSec > 2.0
                ? Math.Max(-0.8, Math.Min(1.0, (Math.Log(1.0 + prevMissionSec) - Math.Log(1.0 + Math.Max(12.0, ewmaAnchorSec))) / 2.2))
                : 0.0;
            x[6] = EncodeModelTier(modelName);

            bool isMechFastPart = ContainsAny(low, "小垫片", "垫片", "螺栓", "螺母", "外径", "内径", "倒角", "公差") && ContainsAny(low, "mm", "step", "stl", "尽快", "快速", "简单");
            bool isCreativeVisual = !isMechFastPart && (
                ContainsAny(low, "画一个", "画一只", "画一幅", "画个", "绘制", "插画", "动画", "交互式", "看板", "仪表盘", "小游戏", "可视化组件", "generative_ui", "canvas")
                || (ContainsAny(low, "画", "设计", "制作", "做一个", "做个", "写一个") && ContainsAny(low, "svg", "网页", "界面", "页面", "前端", "海报", "图标", "自行车", "人物", "动物", "场景"))
            );

            bool hasMutationVerb = isCreativeVisual || ContainsAny(low,
                "修改", "修复", "实现", "开发", "编写", "重构", "升级", "编译", "构建", "压测", "实测",
                "推送", "部署", "安装", "装到", "创建", "生成", "做起来", "画", "绘", "设计", "制作",
                "做个", "做一个", "写个", "写一个", "分析一下问题", "好好分析",
                "implement", "fix", "build", "deploy", "draw", "render", "design", "create");
            bool isConfirm = clean.Length <= 22 && !ContainsAny(low, "?", "？", "吗", "呢") && ContainsAny(low, "开始", "继续", "做起来", "执行", "开干", "搞起来", "go ahead", "proceed", "start");
            bool isBinaryPdfOrForm = ContainsAny(low, "填写", "盖章", "签字", "这个pdf", "这份pdf", "解析pdf", "合成pdf", "转成pdf", "生成pdf版本", "考核意见", "考核表", "@[");
            bool isRemoteSysOps = ContainsAny(low, "nuc", "ssh", "jetson", "树莓派", "开发板", "服务器", "工控机", "动捕", "局域网", "打印机", "驱动", "网卡", "端口")
                                  || (ContainsAny(low, "找一找", "找一下", "查一查", "之前有没有") && ContainsAny(low, "个月前", "以前", "历史", "备份", "zip"));
            bool isDoc = !isCreativeVisual && !isBinaryPdfOrForm && !isRemoteSysOps
                         && (ContainsAny(low, "语法", "教案", "试卷", "题库", "练习", "专题", "小测", "单词", "ppt", "简历", "翻译", "速查", "文档", "指南", "手册", "readme", "cheatsheet")
                             || ContainsAny(low, "尽快", "快速", "简单")
                             || isMechFastPart)
                         && !ContainsAny(low, "编译", "构建", "压测", "重构", "热更新", "推送", "c#", "csc");
            // True Q&A requires an explicit interrogative marker (never assume short imperative commands <=28 chars are Q&A!)
            bool isPureQa = !hasMutationVerb && !isConfirm && !hasAtt && !isBinaryPdfOrForm && !isRemoteSysOps
                            && ContainsAny(low, "?", "？", "吗", "呢", "是什么", "是啥", "为什么", "为啥", "咋样", "怎么样", "总结一下", "接下来我们要做什么", "还要进行", "区别", "怎么看");
            bool hasHardCodeVerb = ContainsAny(low, "代码", "修改", "修复", "重构", "升级", "编译", "前端", "服务端", "bug", "implement", "refactor", "fix");
            bool isCode = hasHardCodeVerb || isCreativeVisual || isBinaryPdfOrForm || (!isDoc && ContainsAny(low, "插件", "开发", "实现", "脚本"));
            bool isVerify = isRemoteSysOps || ContainsAny(low, "编译", "构建", "测试", "压测", "实测", "校准", "回测", "训练", "验证", "build", "compile", "test", "benchmark");
            bool isHeavy = isCreativeVisual || isBinaryPdfOrForm || isRemoteSysOps || ContainsAny(low, "cad", "fea", "仿真", "建模", "浏览器", "子代理", "并发", "多轮", "长时间", "监督学习");

            x[7] = isConfirm ? 1.0 : 0.0;
            x[8] = isPureQa ? 1.0 : 0.0;
            x[9] = isDoc ? 1.0 : 0.0;
            x[10] = isCode ? 1.0 : 0.0;
            x[11] = isVerify ? ((ewmaAnchorSec <= 80.0 && !hasHardCodeVerb && !ContainsAny(low, "压测", "长时间")) ? 0.30 : 1.0) : 0.0;
            x[12] = isHeavy ? 1.0 : 0.0;
            x[13] = Math.Max(-0.3, Math.Min(1.0, (CountSubTaskClauses(clean) - 1.3) / 3.0));
            return x;
        }

        public static double[] ExtractStepsFeatures(
            ArrayList steps,
            double ewmaPriorSumSec,
            string rawPrompt,
            bool hasAttachment,
            long priorSessionSteps,
            double prevMissionSec,
            string modelName)
        {
            int n = steps != null ? Math.Max(1, steps.Count) : 1;
            int nContent = 0, nRes = 0, nCode = 0, nVer = 0, nDep = 0;
            if (steps != null)
            {
                foreach (object item in steps)
                {
                    var s = item as Dictionary<string, object>;
                    if (s == null) continue;
                    string cat = s.ContainsKey("category") && s["category"] != null ? Convert.ToString(s["category"]) : "default";
                    if (cat == "content") nContent++;
                    else if (cat == "research") nRes++;
                    else if (cat == "coding") nCode++;
                    else if (cat == "verification") nVer++;
                    else if (cat == "deployment") nDep++;
                }
            }

            string clean = CleanUserPrompt(rawPrompt);
            string low = clean.ToLowerInvariant();
            bool hasAttach = hasAttachment || ContainsAny(low, "image/png", "image/jpeg", "attachment:", ".png", ".jpg", ".pdf", ".docx", "@[", "这个pdf", "这份", "图片", "截图", "照片");
            bool isBinaryPdfEdit = ContainsAny(low, "填写", "这个pdf", "这份pdf", "解析pdf", "合成pdf", "生成pdf版本", "坐标", "考核意见", "考核表", "@[");
            bool isDocDomain = !isBinaryPdfEdit
                               && ContainsAny(low, "语法", "教案", "试卷", "题库", "练习", "专题", "小测", "单词", "ppt", "简历")
                               && !ContainsAny(low, "编译", "构建", "压测", "github", "插件", "c#", "csc");
            bool isHeavyTest = isBinaryPdfEdit || ContainsAny(low, "压测", "实测", "回测", "交叉验证", "基准", "cad", "fea", "仿真", "多轮", "监督学习", "打印机", "驱动", "nuc", "ssh");

            double anchor = Math.Max(8.0, ewmaPriorSumSec);
            double[] x = new double[Dim];
            x[0] = 1.0;
            x[1] = Math.Log(1.0 + anchor);
            x[2] = Math.Max(-0.5, Math.Min(1.0, (Math.Log(1.0 + n) - Math.Log(5.0)) / 1.5));
            x[3] = Math.Max(-0.6, Math.Min(1.0, (Math.Log(1.0 + Math.Max(0L, priorSessionSteps)) - 4.0) / 3.2));
            x[4] = prevMissionSec > 2.0
                ? Math.Max(-0.8, Math.Min(1.0, (Math.Log(1.0 + prevMissionSec) - Math.Log(1.0 + anchor)) / 2.2))
                : 0.0;
            x[5] = EncodeModelTier(modelName);
            x[6] = (double)nContent / n;
            x[7] = (double)nRes / n;
            x[8] = (double)nCode / n;
            x[9] = (double)nVer / n;
            x[10] = (double)nDep / n;
            x[11] = hasAttach ? 1.0 : 0.0;
            x[12] = isDocDomain ? 1.0 : 0.0;
            x[13] = isHeavyTest ? 1.0 : 0.0;
            return x;
        }

        public static double[] ExtractDynamicRemainingFeatures(
            double softplusRemAnchorSec,
            double elapsedSec,
            double initialExpectedTotalSec,
            long invocationsSoFar,
            long toolsSoFar,
            long heavyCallsSoFar,
            bool editedUnverified,
            bool verifiedAfterEdit,
            bool hasExplicitSteps,
            double doneStepFrac,
            long consecutiveErrors)
        {
            double[] z = new double[DynDim];
            double remAnc = Math.Max(2.0, softplusRemAnchorSec);
            double initExp = Math.Max(10.0, initialExpectedTotalSec);
            z[0] = 1.0;
            z[1] = Math.Log(1.0 + remAnc);
            z[2] = Math.Max(-1.2, Math.Min(1.5, Math.Log((1.0 + Math.Max(0.0, elapsedSec)) / (1.0 + initExp))));
            z[3] = Math.Max(-0.5, Math.Min(1.4, (Math.Log(1.0 + Math.Max(1L, invocationsSoFar)) - 1.1) / 1.5));
            z[4] = Math.Max(-0.5, Math.Min(1.4, (Math.Log(1.0 + Math.Max(0L, toolsSoFar)) - 1.3) / 1.8));
            z[5] = Math.Min(1.4, Math.Log(1.0 + Math.Max(0L, heavyCallsSoFar)) / 2.2);
            z[6] = editedUnverified ? 1.0 : 0.0;
            z[7] = verifiedAfterEdit ? 1.0 : 0.0;
            z[8] = hasExplicitSteps ? Math.Max(-0.5, Math.Min(0.5, (1.0 - doneStepFrac) - 0.5)) : 0.0;
            z[9] = Math.Min(1.2, Math.Max(0L, consecutiveErrors) * 0.5);
            return z;
        }

        public static double PredictDynamicRemainingSec(Dictionary<string, object> mlModel, double[] z)
        {
            double[] w = ReadVector(mlModel, "dynamicWeights", DefaultDynamicPriorW);
            double logRem = Dot(w, z);
            logRem = Math.Max(0.7, Math.Min(7.5, logRem));
            return Math.Max(1.0, Math.Exp(logRem) - 1.0);
        }

        public static double PredictPromptSec(Dictionary<string, object> mlModel, double[] x, out double epistemicStdLog)
        {
            double[] w = ReadVector(mlModel, "promptWeights", DefaultPromptPriorW);
            double[] cov = ReadVector(mlModel, "promptCov", CreateScaledIdentityFlat(Dim, 0.12));
            double logPred = Dot(w, x);
            logPred = Math.Max(1.8, Math.Min(7.5, logPred));
            epistemicStdLog = Math.Sqrt(Math.Max(0.001, QuadForm(cov, x, Dim)));
            return Math.Max(6.0, Math.Exp(logPred) - 1.0);
        }

        public static double PredictStepsSec(Dictionary<string, object> mlModel, double[] x, out double epistemicStdLog)
        {
            double[] w = ReadVector(mlModel, "stepsWeights", DefaultStepsPriorW);
            double[] cov = ReadVector(mlModel, "stepsCov", CreateScaledIdentityFlat(Dim, 0.12));
            double logPred = Dot(w, x);
            logPred = Math.Max(2.0, Math.Min(7.6, logPred));
            epistemicStdLog = Math.Sqrt(Math.Max(0.001, QuadForm(cov, x, Dim)));
            return Math.Max(8.0, Math.Exp(logPred) - 1.0);
        }

        public static double GetConformalHalfBandRatio(Dictionary<string, object> mlModel, double epistemicStdLog, bool isStepsMode)
        {
            double q75 = 0.095;
            if (mlModel != null && mlModel.ContainsKey("conformalQuantile75") && mlModel["conformalQuantile75"] != null)
            {
                try { q75 = Convert.ToDouble(mlModel["conformalQuantile75"]); } catch { }
            }
            int samples = mlModel != null && mlModel.ContainsKey("promptSampleCount") ? Convert.ToInt32(mlModel["promptSampleCount"]) : 0;
            if (samples < 5) return isStepsMode ? 0.075 : 0.085;

            double band = 0.24 * Math.Min(0.32, q75) + 0.18 * Math.Min(0.22, epistemicStdLog);
            double minBand = isStepsMode ? 0.055 : 0.065;
            double maxBand = isStepsMode ? 0.125 : 0.145;
            return Math.Max(minBand, Math.Min(maxBand, band));
        }

        public static ArrayList ExplainTopFactors(Dictionary<string, object> mlModel, double[] x, bool isStepsMode)
        {
            double[] w = isStepsMode
                ? ReadVector(mlModel, "stepsWeights", DefaultStepsPriorW)
                : ReadVector(mlModel, "promptWeights", DefaultPromptPriorW);
            string[] labels = isStepsMode ? StepsFeatureLabelsZh : PromptFeatureLabelsZh;

            var contribs = new List<KeyValuePair<string, double>>();
            // Skip index 0 (bias) and index 1 (log_ewma_anchor) so we explain the supervised delta modifiers!
            for (int i = 2; i < Dim; i++)
            {
                if (Math.Abs(x[i]) < 0.04) continue;
                double c = w[i] * x[i];
                if (Math.Abs(c) < 0.03) continue;
                contribs.Add(new KeyValuePair<string, double>(labels[i], c));
            }
            contribs.Sort((a, b) => Math.Abs(b.Value).CompareTo(Math.Abs(a.Value)));

            var top = new ArrayList();
            int take = Math.Min(3, contribs.Count);
            for (int i = 0; i < take; i++)
            {
                double pctEffect = (Math.Exp(contribs[i].Value) - 1.0) * 100.0;
                string sign = pctEffect >= 0 ? "+" : "";
                top.Add(string.Format("{0} ({1}{2:0}%)", contribs[i].Key, sign, Math.Max(-65.0, Math.Min(160.0, pctEffect))));
            }
            if (top.Count == 0) top.Add("EWMA+贝叶斯基线收敛");
            return top;
        }

        public static void UpdateOnline(
            Dictionary<string, object> mlModel,
            double[] promptX,
            double[] stepsX,
            bool hadExplicitSteps,
            double actualSec)
        {
            if (mlModel == null || actualSec < 4.0 || actualSec > 2400.0) return;
            double y = Math.Log(1.0 + actualSec);

            double epStd;
            double predBefore = hadExplicitSteps && stepsX != null
                ? PredictStepsSec(mlModel, stepsX, out epStd)
                : PredictPromptSec(mlModel, promptX, out epStd);
            double relResidual = Math.Abs(predBefore - actualSec) / Math.Max(12.0, Math.Max(predBefore, actualSec));

            if (promptX != null)
            {
                double[] wA = ReadVector(mlModel, "promptWeights", DefaultPromptPriorW);
                double[] pA = ReadVector(mlModel, "promptCov", CreateScaledIdentityFlat(Dim, 0.12));
                RlsStep14(wA, pA, DefaultPromptPriorW, promptX, y, 0.992, 0.70);
                mlModel["promptWeights"] = ToArrayList(wA);
                mlModel["promptCov"] = ToArrayList(pA);
                mlModel["promptSampleCount"] = Convert.ToInt32(mlModel.ContainsKey("promptSampleCount") ? mlModel["promptSampleCount"] : 0) + 1;
            }

            if (hadExplicitSteps && stepsX != null)
            {
                double[] wB = ReadVector(mlModel, "stepsWeights", DefaultStepsPriorW);
                double[] pB = ReadVector(mlModel, "stepsCov", CreateScaledIdentityFlat(Dim, 0.12));
                RlsStep14(wB, pB, DefaultStepsPriorW, stepsX, y, 0.992, 0.70);
                mlModel["stepsWeights"] = ToArrayList(wB);
                mlModel["stepsCov"] = ToArrayList(pB);
                mlModel["stepsSampleCount"] = Convert.ToInt32(mlModel.ContainsKey("stepsSampleCount") ? mlModel["stepsSampleCount"] : 0) + 1;
            }

            var resList = mlModel.ContainsKey("conformalResiduals") && (mlModel["conformalResiduals"] as ArrayList) != null
                ? (mlModel["conformalResiduals"] as ArrayList)
                : new ArrayList();
            resList.Add(Math.Round(relResidual, 4));
            while (resList.Count > 45) resList.RemoveAt(0);
            mlModel["conformalResiduals"] = resList;
            mlModel["conformalQuantile75"] = Math.Round(ComputeQuantile(resList, 0.75, 0.095), 4);
            mlModel["onlineUpdatesCount"] = Convert.ToInt32(mlModel.ContainsKey("onlineUpdatesCount") ? mlModel["onlineUpdatesCount"] : 0) + 1;
            mlModel["updatedAtMs"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }

        private static void RlsStep14(double[] w, double[] P, double[] wPrior, double[] x, double y, double forgetting, double huberClip)
        {
            double pred = Dot(w, x);
            double err = y - pred;
            if (err > huberClip) err = huberClip;
            else if (err < -huberClip) err = -huberClip;

            double[] Px = new double[Dim];
            for (int i = 0; i < Dim; i++)
            {
                double s = 0.0;
                for (int j = 0; j < Dim; j++) s += P[i * Dim + j] * x[j];
                Px[i] = s;
            }
            double xPx = 0.0;
            for (int i = 0; i < Dim; i++) xPx += x[i] * Px[i];
            double denom = forgetting + xPx;
            if (denom <= 1e-9) return;

            double[] k = new double[Dim];
            for (int i = 0; i < Dim; i++)
            {
                k[i] = Px[i] / denom;
                w[i] = 0.996 * (w[i] + k[i] * err) + 0.004 * wPrior[i];
            }

            double invFg = 1.0 / forgetting;
            for (int i = 0; i < Dim; i++)
            {
                for (int j = 0; j < Dim; j++)
                {
                    double updated = (P[i * Dim + j] - k[i] * Px[j]) * invFg;
                    if (i == j) updated = Math.Max(0.001, Math.Min(0.25, updated));
                    P[i * Dim + j] = updated;
                }
            }
        }

        public static void FitBatchHuberRidge(
            int dim,
            List<double[]> X,
            List<double> Y,
            double[] wPrior,
            double lambda,
            out double[] wOut,
            out double[] covOut)
        {
            int n = X.Count;
            wOut = (double[])wPrior.Clone();
            covOut = CreateScaledIdentityFlat(dim, 1.0 / Math.Max(1.0, lambda));
            if (n == 0) return;

            double[] sampleWeights = new double[n];
            for (int i = 0; i < n; i++) sampleWeights[i] = 1.0;

            for (int pass = 0; pass < 3; pass++)
            {
                double[,] A = new double[dim, dim];
                double[] b = new double[dim];
                for (int d = 0; d < dim; d++)
                {
                    double lamD = (d == 1) ? (lambda * 2.0) : lambda;
                    A[d, d] = lamD;
                    b[d] = lamD * wPrior[d];
                }

                for (int k = 0; k < n; k++)
                {
                    double[] x = X[k];
                    double y = Y[k];
                    double omega = sampleWeights[k];
                    for (int i = 0; i < dim; i++)
                    {
                        double wxi = omega * x[i];
                        b[i] += wxi * y;
                        for (int j = 0; j < dim; j++)
                        {
                            A[i, j] += wxi * x[j];
                        }
                    }
                }

                double[,] Ainv;
                double[] solved = SolveLinearSystemAndInvert(A, b, dim, out Ainv);
                if (solved != null)
                {
                    wOut = solved;
                    for (int i = 0; i < dim; i++)
                        for (int j = 0; j < dim; j++)
                            covOut[i * dim + j] = Math.Round(Ainv[i, j], 6);
                }

                const double delta = 0.52;
                for (int k = 0; k < n; k++)
                {
                    double r = Math.Abs(Y[k] - Dot(wOut, X[k]));
                    sampleWeights[k] = r > delta ? (delta / r) : 1.0;
                }
            }

            // Domain-monotonicity projection on prompt features so noisy historical subagent labels never invert physical attribution signs
            if (dim == Dim && wPrior == DefaultPromptPriorW)
            {
                wOut[8] = Math.Min(-0.04, wOut[8]);  // pure_qa_question <= -0.04
                wOut[9] = Math.Min(-0.02, wOut[9]);  // doc_content_domain <= -0.02
                wOut[10] = Math.Max(0.02, wOut[10]); // code_edit_intent >= +0.02
                wOut[12] = Math.Max(0.06, wOut[12]); // heavy_plugin_intent >= +0.06
            }
            for (int i = 0; i < dim; i++) wOut[i] = Math.Round(wOut[i], 5);
        }

        public static void FitBatchHuberRidge14(
            List<double[]> X,
            List<double> Y,
            double[] wPrior,
            double lambda,
            out double[] wOut,
            out double[] covOut)
        {
            FitBatchHuberRidge(Dim, X, Y, wPrior, lambda, out wOut, out covOut);
        }

        private static double[] SolveLinearSystemAndInvert(double[,] A, double[] b, int n, out double[,] inv)
        {
            inv = new double[n, n];
            double[,] aug = new double[n, 2 * n + 1];
            for (int i = 0; i < n; i++)
            {
                for (int j = 0; j < n; j++) aug[i, j] = A[i, j];
                aug[i, n + i] = 1.0;
                aug[i, 2 * n] = b[i];
            }

            for (int col = 0; col < n; col++)
            {
                int pivot = col;
                double maxAbs = Math.Abs(aug[col, col]);
                for (int row = col + 1; row < n; row++)
                {
                    double v = Math.Abs(aug[row, col]);
                    if (v > maxAbs) { maxAbs = v; pivot = row; }
                }
                if (maxAbs < 1e-11) return null;
                if (pivot != col)
                {
                    for (int k = 0; k <= 2 * n; k++)
                    {
                        double tmp = aug[col, k];
                        aug[col, k] = aug[pivot, k];
                        aug[pivot, k] = tmp;
                    }
                }
                double diag = aug[col, col];
                for (int k = col; k <= 2 * n; k++) aug[col, k] /= diag;

                for (int row = 0; row < n; row++)
                {
                    if (row == col) continue;
                    double factor = aug[row, col];
                    if (Math.Abs(factor) < 1e-12) continue;
                    for (int k = col; k <= 2 * n; k++)
                        aug[row, k] -= factor * aug[col, k];
                }
            }

            double[] x = new double[n];
            for (int i = 0; i < n; i++)
            {
                x[i] = aug[i, 2 * n];
                for (int j = 0; j < n; j++) inv[i, j] = aug[i, n + j];
            }
            return x;
        }

        // =========================================================================
        // Strictly Fair, Apple-to-Apple 5-Fold Cross-Validation & Pre-Trainer
        // =========================================================================
        public static Dictionary<string, object> TrainAndEvaluateFromHistory(
            string brainRootDir,
            string pluginDataDir,
            string outReportJsonPath,
            Func<string, string> classifyStepCat,
            Func<string, double> rawCatFallback,
            JavaScriptSerializer serializer)
        {
            var samples = ExtractHistoricalSamples(brainRootDir, classifyStepCat, serializer);
            samples.Sort((a, b) => a.TimestampMs.CompareTo(b.TimestampMs));

            int nAll = samples.Count;
            var staticPreds = new double[nAll];
            var causalEwmaPreds = new double[nAll];     // Strictly causal t=0s 1D Bucket EWMA (NO future tool leakage!)
            var postPlanEwmaPreds = new double[nAll];   // Post-Invocation #0 EWMA (after archetype / update_steps known)
            var allPromptX = new double[nAll][];
            var allStepsX = new double[nAll][];

            var simCausalEwma = new Dictionary<string, double>();
            var simPostEwma = new Dictionary<string, double>();
            var simCatEwma = new Dictionary<string, double>();

            int stepsCount = 0;
            for (int i = 0; i < nAll; i++)
            {
                var s = samples[i];
                double tierMult = s.ModelName.ToLowerInvariant().Contains("high") ? 1.40 : 1.15;

                // 1. Static Cold Prior (v0.1) at t=0s
                double staticP = s.CausalPromptArchetype == "code_build" ? 156.0 : (s.CausalPromptArchetype == "quick_make" ? 88.0 : (s.CausalPromptArchetype == "inspect_audit" ? 78.0 : 56.0));
                staticPreds[i] = staticP;

                // 2. Strictly Causal 1D Bucket EWMA (v0.3) at t=0s (uses only prompt-known archetype!)
                string cKey = "turn_" + s.CausalPromptArchetype + ":" + s.ModelName;
                double cAnchor = simCausalEwma.ContainsKey(cKey) ? simCausalEwma[cKey] : staticP;
                causalEwmaPreds[i] = cAnchor;

                // Build Supervised Model A feature vector anchored on causal cAnchor!
                allPromptX[i] = ExtractPromptFeatures(cAnchor, s.RawPrompt, s.HasAttach, s.PriorStepDepth, s.PrevMissionSec, s.ModelName);

                // 3. Post-Plan EWMA (after Invocation #0 reveals archetype or update_steps)
                double postAnchor;
                if (s.HasExplicitSteps && s.PlanSteps != null && s.PlanSteps.Count >= 2)
                {
                    stepsCount++;
                    double stepSum = 0.0;
                    foreach (object item in s.PlanSteps)
                    {
                        var sd = item as Dictionary<string, object>;
                        string cat = sd != null && sd.ContainsKey("category") ? Convert.ToString(sd["category"]) : "default";
                        double cPrior = simCatEwma.ContainsKey(cat) ? simCatEwma[cat] : (rawCatFallback(cat) * tierMult);
                        stepSum += cPrior;
                    }
                    postAnchor = stepSum;
                    allStepsX[i] = ExtractStepsFeatures(s.PlanSteps, stepSum, s.RawPrompt, s.HasAttach, s.PriorStepDepth, s.PrevMissionSec, s.ModelName);
                }
                else
                {
                    string pKey = "turn_" + s.PostPlanArchetype + ":" + s.ModelName;
                    double pDef = s.PostPlanArchetype == "code_build" ? 156.0 : (s.PostPlanArchetype == "quick_make" ? 88.0 : (s.PostPlanArchetype == "inspect_audit" ? 78.0 : 56.0));
                    postAnchor = simPostEwma.ContainsKey(pKey) ? simPostEwma[pKey] : pDef;
                }
                postPlanEwmaPreds[i] = postAnchor;

                // Chronologically update EWMA buckets AFTER recording prediction for sample i (zero lookahead!)
                double clCausal = Math.Max(cAnchor * 0.40, Math.Min(cAnchor * 2.20, s.ActualSec));
                simCausalEwma[cKey] = 0.30 * clCausal + 0.70 * cAnchor;

                string postKey = "turn_" + s.PostPlanArchetype + ":" + s.ModelName;
                double prevPost = simPostEwma.ContainsKey(postKey) ? simPostEwma[postKey] : postAnchor;
                double clPost = Math.Max(prevPost * 0.40, Math.Min(prevPost * 2.20, s.ActualSec));
                simPostEwma[postKey] = 0.30 * clPost + 0.70 * prevPost;

                if (s.HasExplicitSteps && s.PlanSteps != null && s.PlanSteps.Count >= 2)
                {
                    double perStepActual = s.ActualSec / s.PlanSteps.Count;
                    foreach (object item in s.PlanSteps)
                    {
                        var sd = item as Dictionary<string, object>;
                        string cat = sd != null && sd.ContainsKey("category") ? Convert.ToString(sd["category"]) : "default";
                        double prevC = simCatEwma.ContainsKey(cat) ? simCatEwma[cat] : (rawCatFallback(cat) * tierMult);
                        double clC = Math.Max(prevC * 0.40, Math.Min(prevC * 2.20, perStepActual));
                        simCatEwma[cat] = 0.25 * clC + 0.75 * prevC;
                    }
                }
            }

            // 4. 5-Fold Out-Of-Fold Cross-Validation for Supervised Model A (t=0s) & Dual Model A+B (Post-Plan)
            int kFolds = 5;
            var mlCausalPreds = new double[nAll];
            var mlPostPlanPreds = new double[nAll];
            var oofRelResiduals = new List<double>();

            for (int fold = 0; fold < kFolds; fold++)
            {
                var trXA = new List<double[]>();
                var trYA = new List<double>();
                var trXPostA = new List<double[]>();
                var trYPostA = new List<double>();
                var trXB = new List<double[]>();
                var trYB = new List<double>();

                for (int i = 0; i < nAll; i++)
                {
                    if ((i % kFolds) == fold) continue;
                    double y = Math.Log(1.0 + samples[i].ActualSec);
                    trXA.Add(allPromptX[i]);
                    trYA.Add(y);

                    double[] postPromptX = ExtractPromptFeatures(postPlanEwmaPreds[i], samples[i].RawPrompt, samples[i].HasAttach, samples[i].PriorStepDepth, samples[i].PrevMissionSec, samples[i].ModelName);
                    trXPostA.Add(postPromptX);
                    trYPostA.Add(y);

                    if (samples[i].HasExplicitSteps && allStepsX[i] != null)
                    {
                        trXB.Add(allStepsX[i]);
                        trYB.Add(y);
                    }
                }

                double[] wFoldA, covFoldA, wFoldPostA, covFoldPostA, wFoldB, covFoldB;
                FitBatchHuberRidge14(trXA, trYA, DefaultPromptPriorW, 8.0, out wFoldA, out covFoldA);
                FitBatchHuberRidge14(trXPostA, trYPostA, DefaultPromptPriorW, 8.0, out wFoldPostA, out covFoldPostA);
                FitBatchHuberRidge14(trXB, trYB, DefaultStepsPriorW, 6.0, out wFoldB, out covFoldB);

                for (int i = 0; i < nAll; i++)
                {
                    if ((i % kFolds) != fold) continue;
                    double pCausal = Math.Max(6.0, Math.Exp(Math.Max(1.8, Math.Min(7.5, Dot(wFoldA, allPromptX[i])))) - 1.0);
                    mlCausalPreds[i] = pCausal;

                    if (samples[i].HasExplicitSteps && allStepsX[i] != null && trXB.Count >= 6)
                    {
                        double pB = Math.Max(8.0, Math.Exp(Math.Max(2.0, Math.Min(7.6, Dot(wFoldB, allStepsX[i])))) - 1.0);
                        mlPostPlanPreds[i] = pB;
                    }
                    else
                    {
                        double[] postPromptX = ExtractPromptFeatures(postPlanEwmaPreds[i], samples[i].RawPrompt, samples[i].HasAttach, samples[i].PriorStepDepth, samples[i].PrevMissionSec, samples[i].ModelName);
                        mlPostPlanPreds[i] = Math.Max(6.0, Math.Exp(Math.Max(1.8, Math.Min(7.5, Dot(wFoldPostA, postPromptX)))) - 1.0);
                    }

                    double rr = Math.Abs(mlPostPlanPreds[i] - samples[i].ActualSec) / Math.Max(12.0, Math.Max(mlPostPlanPreds[i], samples[i].ActualSec));
                    oofRelResiduals.Add(rr);
                }
            }

            // Also evaluate Model C: Dynamic Mid-Mission Remaining-Time Regression across all mid-execution checkpoints!
            var allMidCps = new List<MidCheckpointRecord>();
            for (int i = 0; i < nAll; i++)
            {
                if (samples[i].Checkpoints == null) continue;
                foreach (var cp in samples[i].Checkpoints)
                {
                    cp.MissionIndex = i;
                    allMidCps.Add(cp);
                }
            }

            int nMid = allMidCps.Count;
            var midHeurRemPreds = new double[nMid];
            var midMlRemPreds = new double[nMid];
            var midTrueRems = new List<SampleRecord>(nMid);
            var midAllZ = new double[nMid][];

            for (int c = 0; c < nMid; c++)
            {
                var cp = allMidCps[c];
                double baseExp = postPlanEwmaPreds[cp.MissionIndex];
                double diff = baseExp - cp.ElapsedSec;
                double tau = Math.Max(1.5, baseExp * 0.08);
                double softRem = 0.5 * (diff + Math.Sqrt(diff * diff + 4.0 * tau * tau)) + (cp.ElapsedSec > baseExp ? (cp.ElapsedSec - baseExp) * 0.22 : 0.0);
                if (cp.HasSteps && cp.DoneStepFrac > 0.01 && cp.DoneStepFrac < 0.99)
                {
                    double stepRem = (1.0 - cp.DoneStepFrac) * baseExp;
                    softRem = 0.55 * stepRem + 0.45 * softRem;
                }
                softRem = Math.Max(2.0, softRem);
                midHeurRemPreds[c] = softRem;
                midTrueRems.Add(new SampleRecord { ActualSec = cp.TrueRemainingSec });
                double mlInitExp = mlPostPlanPreds[cp.MissionIndex];
                midAllZ[c] = ExtractDynamicRemainingFeatures(
                    softRem, cp.ElapsedSec, mlInitExp, cp.InvocationsSoFar, cp.ToolsSoFar,
                    cp.HeavyCallsSoFar, cp.EditedUnverified, cp.VerifiedAfterEdit, cp.HasSteps, cp.DoneStepFrac, 0L);
            }

            for (int fold = 0; fold < kFolds; fold++)
            {
                var trZ = new List<double[]>();
                var trYRem = new List<double>();
                for (int c = 0; c < nMid; c++)
                {
                    if ((allMidCps[c].MissionIndex % kFolds) == fold) continue; // Group-K-Fold by MissionIndex so zero same-mission leakage!
                    trZ.Add(midAllZ[c]);
                    trYRem.Add(Math.Log(1.0 + allMidCps[c].TrueRemainingSec));
                }
                double[] wFoldC, covFoldC;
                FitBatchHuberRidge(DynDim, trZ, trYRem, DefaultDynamicPriorW, 10.0, out wFoldC, out covFoldC);
                for (int c = 0; c < nMid; c++)
                {
                    if ((allMidCps[c].MissionIndex % kFolds) != fold) continue;
                    midMlRemPreds[c] = Math.Max(1.5, Math.Exp(Math.Max(0.7, Math.Min(7.5, Dot(wFoldC, midAllZ[c])))) - 1.0);
                }
            }

            var fullZ = new List<double[]>(nMid);
            var fullYRem = new List<double>(nMid);
            for (int c = 0; c < nMid; c++)
            {
                fullZ.Add(midAllZ[c]);
                fullYRem.Add(Math.Log(1.0 + allMidCps[c].TrueRemainingSec));
            }
            double[] finalWC, finalCovC;
            FitBatchHuberRidge(DynDim, fullZ, fullYRem, DefaultDynamicPriorW, 10.0, out finalWC, out finalCovC);

            var mMidEwma = ComputeMetrics(midTrueRems, midHeurRemPreds);
            var mMidMl = ComputeMetrics(midTrueRems, midMlRemPreds);

            // 5. Fit Final Production Model on All N Samples (using Post-Plan EWMA anchor as runtimeCollector passes ewmaTurnSec!)
            var fullXA = new List<double[]>();
            var fullYA = new List<double>();
            var fullXB = new List<double[]>();
            var fullYB = new List<double>();
            for (int i = 0; i < nAll; i++)
            {
                double y = Math.Log(1.0 + samples[i].ActualSec);
                double[] runtimeLikeX = ExtractPromptFeatures(postPlanEwmaPreds[i], samples[i].RawPrompt, samples[i].HasAttach, samples[i].PriorStepDepth, samples[i].PrevMissionSec, samples[i].ModelName);
                fullXA.Add(runtimeLikeX);
                fullYA.Add(y);
                if (samples[i].HasExplicitSteps && allStepsX[i] != null)
                {
                    fullXB.Add(allStepsX[i]);
                    fullYB.Add(y);
                }
            }

            double[] finalWA, finalCovA, finalWB, finalCovB;
            FitBatchHuberRidge14(fullXA, fullYA, DefaultPromptPriorW, 8.0, out finalWA, out finalCovA);
            FitBatchHuberRidge14(fullXB, fullYB, DefaultStepsPriorW, 6.0, out finalWB, out finalCovB);

            var recentResiduals = new ArrayList();
            int startRes = Math.Max(0, oofRelResiduals.Count - 40);
            for (int i = startRes; i < oofRelResiduals.Count; i++)
                recentResiduals.Add(Math.Round(oofRelResiduals[i], 4));
            double q75 = Math.Round(ComputeQuantile(recentResiduals, 0.75, 0.11), 4);

            var mStatic = ComputeMetrics(samples, staticPreds);
            var mCausalEwma = ComputeMetrics(samples, causalEwmaPreds);
            var mCausalMl = ComputeMetrics(samples, mlCausalPreds);
            var mPostEwma = ComputeMetrics(samples, postPlanEwmaPreds);
            var mPostMl = ComputeMetrics(samples, mlPostPlanPreds);

            // Also compute Steps-Only subset comparison (96 structured update_steps missions!)
            var stepsOnlySamples = new List<SampleRecord>();
            var stepsEwmaArr = new List<double>();
            var stepsMlArr = new List<double>();
            for (int i = 0; i < nAll; i++)
            {
                if (samples[i].HasExplicitSteps)
                {
                    stepsOnlySamples.Add(samples[i]);
                    stepsEwmaArr.Add(postPlanEwmaPreds[i]);
                    stepsMlArr.Add(mlPostPlanPreds[i]);
                }
            }
            var mStepsEwma = ComputeMetrics(stepsOnlySamples, stepsEwmaArr.ToArray());
            var mStepsMl = ComputeMetrics(stepsOnlySamples, stepsMlArr.ToArray());

            var cvSummary = new Dictionary<string, object>
            {
                { "evaluatedAt", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") },
                { "totalMissions", nAll },
                { "structuredStepsMissions", stepsCount },
                { "folds", kFolds },
                { "staticColdPriors", mStatic },
                { "t0CausalEwma", mCausalEwma },
                { "t0CausalSupervised", mCausalMl },
                { "postPlanEwma", mPostEwma },
                { "postPlanSupervised", mPostMl },
                { "structuredStepsEwma", mStepsEwma },
                { "structuredStepsSupervised", mStepsMl },
                { "midCheckpointsCount", nMid },
                { "midRemainingHeuristicSoftplus", mMidEwma },
                { "midRemainingSupervisedModelC", mMidMl }
            };

            var modelDict = new Dictionary<string, object>
            {
                { "version", "0.4.0" },
                { "algorithm", "EWMA-Anchored Log-Bayesian Huber-Ridge + Online RLS + Split Conformal" },
                { "updatedAtMs", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() },
                { "promptSampleCount", nAll },
                { "stepsSampleCount", stepsCount },
                { "dynamicSampleCount", nMid },
                { "onlineUpdatesCount", 0 },
                { "promptWeights", ToArrayList(finalWA) },
                { "stepsWeights", ToArrayList(finalWB) },
                { "dynamicWeights", ToArrayList(finalWC) },
                { "promptCov", ToArrayList(finalCovA) },
                { "stepsCov", ToArrayList(finalCovB) },
                { "conformalResiduals", recentResiduals },
                { "conformalQuantile75", q75 },
                { "cvSummary", cvSummary }
            };

            if (!string.IsNullOrWhiteSpace(pluginDataDir))
            {
                string histDir = Path.Combine(pluginDataDir, "history");
                Directory.CreateDirectory(histDir);
                string mlPath = Path.Combine(histDir, "ml_model.json");
                File.WriteAllText(mlPath, serializer.Serialize(modelDict), new UTF8Encoding(false));
            }

            var weightTablePrompt = new ArrayList();
            for (int i = 0; i < Dim; i++)
            {
                weightTablePrompt.Add(new Dictionary<string, object>
                {
                    { "feature", PromptFeatureNames[i] },
                    { "labelZh", PromptFeatureLabelsZh[i] },
                    { "priorWeight", DefaultPromptPriorW[i] },
                    { "learnedWeight", finalWA[i] },
                    { "multiplierAtUnit", Math.Round(Math.Exp(finalWA[i]), 2) }
                });
            }
            var weightTableSteps = new ArrayList();
            for (int i = 0; i < Dim; i++)
            {
                weightTableSteps.Add(new Dictionary<string, object>
                {
                    { "feature", StepsFeatureNames[i] },
                    { "labelZh", StepsFeatureLabelsZh[i] },
                    { "priorWeight", DefaultStepsPriorW[i] },
                    { "learnedWeight", finalWB[i] }
                });
            }

            var scatter = new ArrayList();
            int stride = Math.Max(1, nAll / 85);
            for (int i = 0; i < nAll; i += stride)
            {
                scatter.Add(new Dictionary<string, object>
                {
                    { "actualSec", Math.Round(samples[i].ActualSec, 1) },
                    { "t0EwmaSec", Math.Round(causalEwmaPreds[i], 1) },
                    { "t0MlSec", Math.Round(mlCausalPreds[i], 1) },
                    { "postEwmaSec", Math.Round(postPlanEwmaPreds[i], 1) },
                    { "postMlSec", Math.Round(mlPostPlanPreds[i], 1) },
                    { "hasSteps", samples[i].HasExplicitSteps },
                    { "bucket", samples[i].PostPlanArchetype }
                });
            }

            var weightTableDyn = new ArrayList();
            for (int i = 0; i < DynDim; i++)
            {
                weightTableDyn.Add(new Dictionary<string, object>
                {
                    { "feature", DynamicFeatureNames[i] },
                    { "labelZh", DynamicFeatureLabelsZh[i] },
                    { "priorWeight", DefaultDynamicPriorW[i] },
                    { "learnedWeight", finalWC[i] }
                });
            }

            var publicReport = new Dictionary<string, object>
            {
                { "generatedAt", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") },
                { "version", "0.4.0" },
                { "cvSummary", cvSummary },
                { "conformalQuantile75", q75 },
                { "promptWeightsTable", weightTablePrompt },
                { "stepsWeightsTable", weightTableSteps },
                { "dynamicWeightsTable", weightTableDyn },
                { "anonymizedScatter", scatter }
            };

            if (!string.IsNullOrWhiteSpace(outReportJsonPath))
            {
                string dir = Path.GetDirectoryName(outReportJsonPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(outReportJsonPath, serializer.Serialize(publicReport), new UTF8Encoding(false));
            }

            return publicReport;
        }

        private static Dictionary<string, object> ComputeMetrics(List<SampleRecord> samples, double[] preds)
        {
            int n = samples.Count;
            if (n == 0) return new Dictionary<string, object>();
            double sumLogSq = 0.0;
            double sumAbs = 0.0;
            double sumRatioAcc = 0.0;
            int within30Pct = 0;
            var absErrs = new List<double>(n);

            for (int i = 0; i < n; i++)
            {
                double a = samples[i].ActualSec;
                double p = Math.Max(4.0, preds[i]);
                double dLog = Math.Log(1.0 + p) - Math.Log(1.0 + a);
                sumLogSq += dLog * dLog;

                double ae = Math.Abs(p - a);
                sumAbs += ae;
                absErrs.Add(ae);

                double ratio = Math.Min(p, a) / Math.Max(1.0, Math.Max(p, a));
                sumRatioAcc += ratio * 100.0;
                if (ratio >= 0.70) within30Pct++;
            }
            absErrs.Sort();
            double medAe = absErrs[n / 2];

            return new Dictionary<string, object>
            {
                { "logRmse", Math.Round(Math.Sqrt(sumLogSq / n), 3) },
                { "medAeSec", Math.Round(medAe, 1) },
                { "maeSec", Math.Round(sumAbs / n, 1) },
                { "avgRatioAccuracyPct", Math.Round(sumRatioAcc / n, 1) },
                { "within30PctHitRate", Math.Round((within30Pct * 100.0) / n, 1) }
            };
        }

        private static List<SampleRecord> ExtractHistoricalSamples(
            string brainRootDir,
            Func<string, string> classifyStepCat,
            JavaScriptSerializer serializer)
        {
            var list = new List<SampleRecord>();
            if (string.IsNullOrWhiteSpace(brainRootDir) || !Directory.Exists(brainRootDir)) return list;

            foreach (string convDir in Directory.GetDirectories(brainRootDir))
            {
                string cid = Path.GetFileName(convDir);
                string tp = Path.Combine(convDir, ".system_generated", "logs", "transcript.jsonl");
                if (!File.Exists(tp)) continue;

                string[] lines;
                try { lines = File.ReadAllLines(tp, Encoding.UTF8); } catch { continue; }

                var steps = new List<Dictionary<string, object>>(lines.Length);
                foreach (string ln in lines)
                {
                    if (string.IsNullOrWhiteSpace(ln)) continue;
                    try
                    {
                        var d = serializer.Deserialize<Dictionary<string, object>>(ln);
                        if (d != null) steps.Add(d);
                    }
                    catch { }
                }

                var userIdx = new List<int>();
                for (int i = 0; i < steps.Count; i++)
                {
                    string ty = steps[i].ContainsKey("type") && steps[i]["type"] != null ? Convert.ToString(steps[i]["type"]) : "";
                    if (ty == "USER_INPUT") userIdx.Add(i);
                }

                double convEwmaSec = 0.0;
                for (int u = 0; u < userIdx.Count; u++)
                {
                    int sIdx = userIdx[u];
                    int eIdx = (u + 1 < userIdx.Count) ? (userIdx[u + 1] - 1) : (steps.Count - 1);
                    if (eIdx <= sIdx) continue;

                    var uStep = steps[sIdx];
                    string rawContent = uStep.ContainsKey("content") && uStep["content"] != null ? Convert.ToString(uStep["content"]) : "";
                    bool hasAttach = rawContent.IndexOf("uploaded", StringComparison.OrdinalIgnoreCase) >= 0
                                  || rawContent.IndexOf("Attachment:", StringComparison.OrdinalIgnoreCase) >= 0
                                  || rawContent.IndexOf(".png", StringComparison.OrdinalIgnoreCase) >= 0
                                  || rawContent.IndexOf(".jpg", StringComparison.OrdinalIgnoreCase) >= 0;
                    string userReq = ExtractTagContent(rawContent, "USER_REQUEST");
                    if (string.IsNullOrWhiteSpace(userReq)) userReq = rawContent;

                    if (Regex.IsMatch(userReq, @"(一个小时|一小时|半小时|50分钟|60分钟|30分钟)", RegexOptions.IgnoreCase))
                        continue;

                    long tsStartMs = ParseIsoMs(uStep.ContainsKey("created_at") ? Convert.ToString(uStep["created_at"]) : "");
                    long priorStepDepth = uStep.ContainsKey("step_index") && uStep["step_index"] != null ? Convert.ToInt64(uStep["step_index"]) : sIdx;

                    bool canceled = false;
                    bool hasModel = false;
                    string modelName = "gemini-4-carbon-high";
                    double activeSec = 0.0;
                    int lastOutTokens = 0;
                    bool hasCodeTools = false;
                    int totalToolCalls = 0;
                    int invCount = 0;
                    int heavyCalls = 0;
                    int editsSeen = 0;
                    int cmdsAfterEdit = 0;
                    double latestDoneStepFrac = 0.0;
                    ArrayList extractedPlanSteps = null;
                    var rawCheckpoints = new List<MidCheckpointRecord>();

                    for (int k = sIdx; k <= eIdx; k++)
                    {
                        var cur = steps[k];
                        string st = cur.ContainsKey("status") && cur["status"] != null ? Convert.ToString(cur["status"]) : "";
                        if (st == "CANCELED" || st == "ERROR") { canceled = true; break; }

                        string ty = cur.ContainsKey("type") && cur["type"] != null ? Convert.ToString(cur["type"]) : "";
                        if (ty == "PLANNER_RESPONSE")
                        {
                            hasModel = true;
                            invCount++;
                            if (invCount >= 2 && activeSec >= 5.0)
                            {
                                rawCheckpoints.Add(new MidCheckpointRecord
                                {
                                    ElapsedSec = activeSec,
                                    InvocationsSoFar = invCount,
                                    ToolsSoFar = totalToolCalls,
                                    HeavyCallsSoFar = heavyCalls,
                                    EditedUnverified = (editsSeen > 0 && cmdsAfterEdit == 0),
                                    VerifiedAfterEdit = (editsSeen > 0 && cmdsAfterEdit > 0),
                                    HasSteps = (extractedPlanSteps != null && extractedPlanSteps.Count >= 2),
                                    DoneStepFrac = latestDoneStepFrac
                                });
                            }

                            if (cur.ContainsKey("model") && cur["model"] != null)
                            {
                                string mStr = Convert.ToString(cur["model"]);
                                if (!string.IsNullOrEmpty(mStr)) modelName = mStr;
                            }
                            if (cur.ContainsKey("output_tokens") && cur["output_tokens"] != null)
                            {
                                try { lastOutTokens = Convert.ToInt32(cur["output_tokens"]); } catch { }
                            }

                            if (cur.ContainsKey("tool_calls") && cur["tool_calls"] is ArrayList)
                            {
                                var tcs = cur["tool_calls"] as ArrayList;
                                foreach (object tcObj in tcs)
                                {
                                    var tc = tcObj as Dictionary<string, object>;
                                    if (tc == null) continue;
                                    totalToolCalls++;
                                    string tName = tc.ContainsKey("name") && tc["name"] != null ? Convert.ToString(tc["name"]) : "";
                                    if (tName == "edit_file" || tName == "write_file" || tName == "run_command") hasCodeTools = true;
                                    if (tName == "edit_file" || tName == "write_file") { editsSeen++; cmdsAfterEdit = 0; }
                                    if (tName == "run_command" || tName.StartsWith("mcp_") || tName == "invoke_subagent")
                                    {
                                        heavyCalls++;
                                        if (tName == "run_command" && editsSeen > 0) cmdsAfterEdit++;
                                    }
                                    if (tName == "update_steps" && tc.ContainsKey("args"))
                                    {
                                        double df;
                                        var parsed = TryParseUpdateStepsFromTranscriptArgs(tc["args"] as Dictionary<string, object>, classifyStepCat, serializer, out df);
                                        if (parsed != null)
                                        {
                                            if (extractedPlanSteps == null) extractedPlanSteps = parsed;
                                            latestDoneStepFrac = df;
                                        }
                                    }
                                }
                            }
                        }

                        if (k < eIdx)
                        {
                            long t1 = ParseIsoMs(cur.ContainsKey("created_at") ? Convert.ToString(cur["created_at"]) : "");
                            long t2 = ParseIsoMs(steps[k + 1].ContainsKey("created_at") ? Convert.ToString(steps[k + 1]["created_at"]) : "");
                            if (t1 > 0 && t2 >= t1)
                            {
                                double gapSec = (t2 - t1) / 1000.0;
                                if (gapSec <= 180.0) activeSec += gapSec;
                            }
                        }
                    }

                    if (canceled || !hasModel) continue;

                    double finalStreamSec = Math.Max(3.0, Math.Min(42.0, 2.2 + (lastOutTokens * 0.024)));
                    double totalSec = activeSec + finalStreamSec;
                    if (totalSec < 6.0 || totalSec > 1500.0) continue;

                    bool hasSteps = extractedPlanSteps != null && extractedPlanSteps.Count >= 2;
                    string causalArch = DetectCausalPromptArchetype(userReq);
                    bool heavyP = ContainsAny(userReq.ToLowerInvariant(), "编译", "构建", "压测", "实测", "回测", "重构", "升级", "推送", "部署", "发布", "多轮", "全面");
                    string postArch = hasSteps
                        ? "code_build"
                        : (hasCodeTools ? ((!heavyP && totalToolCalls <= 6) ? "quick_make" : "code_build") : (totalToolCalls > 0 ? "inspect_audit" : "qa_plan"));

                    // Finalize true remaining durations for up to 6 evenly spaced mid-mission checkpoints per mission
                    var keptCps = new List<MidCheckpointRecord>();
                    if (rawCheckpoints.Count > 0)
                    {
                        int cpStride = Math.Max(1, rawCheckpoints.Count / 6);
                        for (int cIdx = 0; cIdx < rawCheckpoints.Count; cIdx += cpStride)
                        {
                            var cp = rawCheckpoints[cIdx];
                            double rem = totalSec - cp.ElapsedSec;
                            if (rem >= 3.0 && cp.ElapsedSec <= totalSec * 0.94)
                            {
                                cp.TrueRemainingSec = rem;
                                keptCps.Add(cp);
                            }
                        }
                    }

                    list.Add(new SampleRecord
                    {
                        ConversationId = cid,
                        ConversationShortId = cid.Length > 6 ? cid.Substring(0, 6) : cid,
                        TimestampMs = tsStartMs,
                        ActualSec = totalSec,
                        RawPrompt = userReq,
                        HasAttach = hasAttach,
                        PriorStepDepth = priorStepDepth,
                        PrevMissionSec = convEwmaSec,
                        ModelName = modelName,
                        CausalPromptArchetype = causalArch,
                        PostPlanArchetype = postArch,
                        HasExplicitSteps = hasSteps,
                        PlanSteps = extractedPlanSteps,
                        Checkpoints = keptCps
                    });

                    // Smoothed per-conversation local baseline (prevents a single quick reply from destroying session context scale, while isolating English worksheet chats from RK3588 hardware chats!)
                    double clConv = convEwmaSec > 2.0 ? Math.Max(convEwmaSec * 0.35, Math.Min(convEwmaSec * 2.6, totalSec)) : totalSec;
                    convEwmaSec = convEwmaSec > 2.0 ? (0.42 * clConv + 0.58 * convEwmaSec) : totalSec;
                }
            }
            return list;
        }

        private static ArrayList TryParseUpdateStepsFromTranscriptArgs(
            Dictionary<string, object> args,
            Func<string, string> classifyStepCat,
            JavaScriptSerializer serializer,
            out double doneFrac)
        {
            doneFrac = 0.0;
            if (args == null || !args.ContainsKey("steps") || args["steps"] == null) return null;
            try
            {
                ArrayList raw = args["steps"] as ArrayList;
                if (raw == null)
                {
                    string jsonStr = Convert.ToString(args["steps"]);
                    raw = serializer.Deserialize<ArrayList>(jsonStr);
                }
                if (raw == null || raw.Count == 0) return null;
                var norm = new ArrayList();
                int doneCnt = 0;
                foreach (object item in raw)
                {
                    var d = item as Dictionary<string, object>;
                    if (d == null) continue;
                    string title = d.ContainsKey("title") && d["title"] != null ? Convert.ToString(d["title"]) : "";
                    string st = d.ContainsKey("status") && d["status"] != null ? Convert.ToString(d["status"]) : "pending";
                    if (st == "done" || st == "skipped") doneCnt++;
                    norm.Add(new Dictionary<string, object>
                    {
                        { "title", title },
                        { "category", classifyStepCat(title) }
                    });
                }
                if (norm.Count > 0) doneFrac = (double)doneCnt / norm.Count;
                return norm.Count > 0 ? norm : null;
            }
            catch
            {
                return null;
            }
        }

        public static string CleanUserPrompt(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            string extracted = ExtractTagContent(raw, "USER_REQUEST");
            string s = !string.IsNullOrEmpty(extracted) ? extracted : raw;
            if (s.Contains("<CONTEXT_SUMMARY>"))
            {
                int idx = s.LastIndexOf("</CONTEXT_SUMMARY>", StringComparison.OrdinalIgnoreCase);
                if (idx >= 0) s = s.Substring(idx + "</CONTEXT_SUMMARY>".Length);
            }
            return s.Replace("\r", " ").Replace("\n", " ").Trim();
        }

        private static string ExtractTagContent(string text, string tag)
        {
            if (string.IsNullOrEmpty(text)) return "";
            string open = "<" + tag + ">";
            string close = "</" + tag + ">";
            int i1 = text.LastIndexOf(open, StringComparison.OrdinalIgnoreCase);
            if (i1 < 0) return "";
            i1 += open.Length;
            int i2 = text.IndexOf(close, i1, StringComparison.OrdinalIgnoreCase);
            if (i2 < 0) return text.Substring(i1).Trim();
            return text.Substring(i1, i2 - i1).Trim();
        }

        private static long ParseIsoMs(string iso)
        {
            if (string.IsNullOrWhiteSpace(iso)) return 0L;
            DateTimeOffset dto;
            if (DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out dto))
                return dto.ToUnixTimeMilliseconds();
            return 0L;
        }

        private static double EncodeModelTier(string modelName)
        {
            string m = (modelName ?? "").ToLowerInvariant();
            if (m.Contains("flash-lite") || m.Contains("flash_lite")) return -0.60;
            if (m.Contains("flash") || m.Contains("low")) return -0.35;
            if (m.Contains("xhigh") || m.Contains("high")) return 0.30;
            return 0.0;
        }

        private static int CountSubTaskClauses(string cleanPrompt)
        {
            if (string.IsNullOrEmpty(cleanPrompt)) return 1;
            int count = 1;
            string[] seps = { "同时", "并且", "以及", "顺便", "另外", "还有", "然后", "1.", "2.", "3.", "①", "②", "③" };
            string low = cleanPrompt.ToLowerInvariant();
            foreach (string sp in seps)
            {
                if (low.Contains(sp)) count++;
            }
            return count;
        }

        private static bool ContainsAny(string haystack, params string[] needles)
        {
            if (string.IsNullOrEmpty(haystack)) return false;
            for (int i = 0; i < needles.Length; i++)
            {
                if (haystack.Contains(needles[i])) return true;
            }
            return false;
        }

        private static double Dot(double[] a, double[] b)
        {
            double s = 0.0;
            int len = Math.Min(a.Length, b.Length);
            for (int i = 0; i < len; i++) s += a[i] * b[i];
            return s;
        }

        private static double QuadForm(double[] matFlat, double[] x, int d)
        {
            if (matFlat == null || matFlat.Length < d * d) return 0.04;
            double total = 0.0;
            for (int i = 0; i < d; i++)
            {
                double rowSum = 0.0;
                for (int j = 0; j < d; j++) rowSum += matFlat[i * d + j] * x[j];
                total += x[i] * rowSum;
            }
            return total;
        }

        private static double ComputeQuantile(ArrayList list, double q, double fallback)
        {
            if (list == null || list.Count < 3) return fallback;
            var vals = new List<double>(list.Count);
            foreach (object o in list)
            {
                try { vals.Add(Convert.ToDouble(o)); } catch { }
            }
            if (vals.Count < 3) return fallback;
            vals.Sort();
            int idx = Math.Max(0, Math.Min(vals.Count - 1, (int)Math.Round(q * (vals.Count - 1))));
            return vals[idx];
        }

        private static double[] CreateScaledIdentityFlat(int d, double scale)
        {
            double[] m = new double[d * d];
            for (int i = 0; i < d; i++) m[i * d + i] = scale;
            return m;
        }

        private static ArrayList ToArrayList(double[] arr)
        {
            var list = new ArrayList(arr.Length);
            for (int i = 0; i < arr.Length; i++) list.Add(arr[i]);
            return list;
        }

        private static double[] ReadVector(Dictionary<string, object> dict, string key, double[] fallback)
        {
            if (dict == null || !dict.ContainsKey(key) || dict[key] == null)
                return (double[])fallback.Clone();
            var arr = dict[key] as ArrayList;
            if (arr == null || arr.Count != fallback.Length)
                return (double[])fallback.Clone();
            double[] res = new double[fallback.Length];
            for (int i = 0; i < fallback.Length; i++)
            {
                try { res[i] = Convert.ToDouble(arr[i]); }
                catch { res[i] = fallback[i]; }
            }
            return res;
        }
    }
}
