#!/usr/bin/env python3
"""
Cross-platform zero-dependency lifecycle hook collector for Antigravity Task ETA.
Supports whole-mission cumulative tracking across background wakeups, initial baseline
vs live revised total duration estimates, explicit target duration detection, and
per-step sub-phase breakdown.
"""

import json
import math
import os
import re
import sys
import time
from pathlib import Path

IDLE_GAP_CAP_MS = 120_000
BG_GAP_CAP_MS = 14_400_000
ML_DIM = 14
DEFAULT_PROMPT_W = [0.00, 1.00, 0.12, 0.15, 0.18, 0.28, 0.15, 0.24, -0.38, -0.25, 0.16, 0.22, 0.20, 0.16]
DEFAULT_STEPS_W = [0.00, 1.00, 0.12, 0.18, 0.22, 0.12, -0.28, -0.10, 0.08, 0.18, 0.04, 0.12, -0.35, 0.25]


def extract_prompt_features(ewma_anchor: float, raw_prompt: str, prior_steps: int, prev_sec: float, model_name: str) -> list[float]:
    clean = " ".join((raw_prompt or "").split())
    low = clean.lower()
    m = (model_name or "").lower()
    tier = -0.60 if ("flash-lite" in m or "flash_lite" in m) else (-0.35 if "flash" in m else (0.30 if "high" in m else 0.0))
    has_att = 1.0 if any(k in low for k in ("image/", "attachment:", ".png", ".jpg", "图片", "截图")) else 0.0
    is_mech = any(k in low for k in ("小垫片", "垫片", "外径", "内径", "倒角")) and any(k in low for k in ("mm", "step", "stl", "尽快", "快速"))
    is_vis = (not is_mech) and any(k in low for k in ("画一个", "画一只", "画一幅", "画个", "绘制", "插画", "动画", "交互式", "看板", "仪表盘", "svg", "canvas", "generative_ui"))
    has_mut = is_vis or any(k in low for k in ("修改", "修复", "实现", "开发", "编写", "重构", "升级", "编译", "构建", "压测", "实测", "推送", "部署", "安装", "装到", "创建", "生成", "做起来", "画", "绘", "设计", "制作", "做个", "做一个", "写个", "写一个", "implement", "fix", "build", "deploy", "draw", "render"))
    is_conf = 1.0 if (len(clean) <= 22 and not any(q in low for q in ("?", "？", "吗", "呢")) and any(k in low for k in ("开始", "继续", "做起来", "执行", "go ahead", "start"))) else 0.0
    is_doc = 1.0 if ((not is_vis) and any(k in low for k in ("语法", "教案", "试卷", "题库", "专题", "pdf", "docx", "ppt", "简历", "翻译", "自我鉴定", "速查", "文档", "指南", "readme")) and not any(b in low for b in ("编译", "构建", "压测", "重构", "c#"))) else 0.0
    is_qa = 1.0 if (not has_mut and not is_conf and not has_att and any(k in low for k in ("?", "？", "吗", "呢", "是什么", "是啥", "为什么", "咋样", "总结一下", "接下来我们要做什么"))) else 0.0
    is_code = 1.0 if (is_vis or any(k in low for k in ("代码", "修改", "修复", "重构", "升级", "前端", "服务端", "implement", "fix")) or (is_doc == 0.0 and any(k in low for k in ("插件", "开发", "实现")))) else 0.0
    is_ver = 1.0 if any(k in low for k in ("编译", "构建", "测试", "压测", "实测", "校准", "回测", "训练", "build", "test", "benchmark")) else 0.0
    is_hvy = 1.0 if (is_vis or any(k in low for k in ("cad", "fea", "仿真", "浏览器", "子代理", "并发", "多轮", "监督学习"))) else 0.0
    clauses = 1 + sum(1 for sp in ("同时", "并且", "以及", "另外", "还有", "1.", "2.", "3.") if sp in low)
    anc = max(6.0, ewma_anchor)
    return [
        1.0,
        math.log(1.0 + anc),
        max(-0.6, min(0.9, (math.log(1.0 + len(clean)) - 3.4) / 3.0)),
        has_att,
        max(-0.6, min(1.0, (math.log(1.0 + max(0, prior_steps)) - 3.8) / 3.2)),
        max(-0.8, min(1.0, (math.log(1.0 + prev_sec) - math.log(1.0 + max(12.0, anc))) / 2.2)) if prev_sec > 2.0 else 0.0,
        tier, is_conf, is_qa, is_doc, is_code, is_ver, is_hvy,
        max(-0.3, min(1.0, (clauses - 1.3) / 3.0)),
    ]


def ml_predict_sec(weights: list[float], x: list[float], lo_log: float = 1.8, hi_log: float = 7.5) -> float:
    dot = sum(w * xi for w, xi in zip(weights, x))
    return max(6.0, math.exp(max(lo_log, min(hi_log, dot))) - 1.0)


def ml_rls_update(ml: dict, x: list[float], actual_sec: float) -> None:
    if not (4.0 <= actual_sec <= 2400.0):
        return
    w = list(ml.get("promptWeights") or DEFAULT_PROMPT_W)
    if len(w) != ML_DIM:
        w = list(DEFAULT_PROMPT_W)
    cov = list(ml.get("promptCov") or [0.35 if i == j else 0.0 for i in range(ML_DIM) for j in range(ML_DIM)])
    if len(cov) != ML_DIM * ML_DIM:
        cov = [0.35 if i == j else 0.0 for i in range(ML_DIM) for j in range(ML_DIM)]
    y = math.log(1.0 + actual_sec)
    pred_sec = ml_predict_sec(w, x)
    rel_res = abs(pred_sec - actual_sec) / max(12.0, pred_sec, actual_sec)
    err = max(-0.75, min(0.75, y - sum(wi * xi for wi, xi in zip(w, x))))
    px = [sum(cov[i * ML_DIM + j] * x[j] for j in range(ML_DIM)) for i in range(ML_DIM)]
    denom = 0.99 + sum(x[i] * px[i] for i in range(ML_DIM))
    if denom > 1e-9:
        k = [px[i] / denom for i in range(ML_DIM)]
        w = [round(0.995 * (w[i] + k[i] * err) + 0.005 * DEFAULT_PROMPT_W[i], 5) for i in range(ML_DIM)]
        for i in range(ML_DIM):
            for j in range(ML_DIM):
                v = (cov[i * ML_DIM + j] - k[i] * px[j]) / 0.99
                cov[i * ML_DIM + j] = round(max(0.002, min(0.45, v)) if i == j else v, 6)
    ml["promptWeights"] = w
    ml["promptCov"] = cov
    ml["promptSampleCount"] = int(ml.get("promptSampleCount", 0) or 0) + 1
    ml["onlineUpdatesCount"] = int(ml.get("onlineUpdatesCount", 0) or 0) + 1
    res = list(ml.get("conformalResiduals") or [])
    res.append(round(rel_res, 4))
    res = res[-45:]
    ml["conformalResiduals"] = res
    s_res = sorted(res)
    ml["conformalQuantile75"] = s_res[min(len(s_res) - 1, round(0.75 * (len(s_res) - 1)))] if len(s_res) >= 3 else 0.095
    ml["updatedAtMs"] = int(time.time() * 1000)


def now_ms() -> int:
    return int(time.time() * 1000)


def sanitize_id(raw: str) -> str:
    cleaned = re.sub(r"[^A-Za-z0-9_-]", "", raw or "")
    return cleaned or "default"


def resolve_data_dir() -> Path:
    plugin_data = os.environ.get("PLUGIN_DATA", "").strip()
    if plugin_data:
        return Path(plugin_data)
    agy_data = Path.home() / ".gemini" / "antigravity" / "plugin_data" / "task-eta"
    if agy_data.exists():
        return agy_data
    return Path.home() / ".cache" / "antigravity-task-eta"


def load_json(path: Path) -> dict:
    try:
        if path.exists():
            return json.loads(path.read_text(encoding="utf-8"))
    except Exception:
        pass
    return {}


def save_json_atomic(path: Path, data: dict) -> None:
    try:
        tmp = path.with_suffix(path.suffix + ".tmp")
        tmp.write_text(json.dumps(data, ensure_ascii=False), encoding="utf-8")
        os.replace(tmp, path)
    except Exception:
        pass


def render_bar(pct: int, width: int = 16) -> str:
    filled = max(0, min(width, round((pct / 100.0) * width)))
    return ("█" * filled) + ("░" * (width - filled))


def format_duration(sec: int) -> str:
    sec = max(0, int(sec))
    if sec < 60:
        return f"{sec}s"
    if sec < 3600:
        m, s = divmod(sec, 60)
        return f"{m}m {s}s" if s else f"{m}m"
    h, rem = divmod(sec, 3600)
    m = rem // 60
    return f"{h}h {m}m" if m else f"{h}h"


def parse_explicit_target_seconds(text: str) -> int:
    if not text:
        return 0
    s = text.lower()
    best = 0
    if "半个小时" in s or "半小时" in s:
        best = max(best, 1800)
    if "一个半小时" in s or "一小时半" in s:
        best = max(best, 5400)
    elif "一个小时" in s or "一小时" in s:
        best = max(best, 3600)
    if any(k in s for k in ("两个小时", "两小时", "二小时")):
        best = max(best, 7200)
    if "三个小时" in s or "三小时" in s:
        best = max(best, 10800)

    cn_mins = {
        "十分钟": 600, "十五分钟": 900, "二十分钟": 1200,
        "三十分钟": 1800, "四十五分钟": 2700, "六十分钟": 3600, "九十分钟": 5400,
    }
    for k, v in cn_mins.items():
        if k in s:
            best = max(best, v)

    for m in re.finditer(r"(\d+(?:\.\d+)?)\s*(?:个)?(?:小时|钟头|hours?|hrs?\b)", s):
        sec = round(float(m.group(1)) * 3600)
        if 60 <= sec <= 86400:
            best = max(best, sec)
    for m in re.finditer(r"(\d+(?:\.\d+)?)\s*(?:分钟|min(?:ute)?s?\b)", s):
        sec = round(float(m.group(1)) * 60)
        if 60 <= sec <= 86400:
            best = max(best, sec)
    return best


def inspect_tool_for_explicit_target(state: dict, tool_name: str, args: dict) -> None:
    if not isinstance(args, dict):
        return
    cur = int(state.get("explicitTargetSec", 0))
    cand = 0
    if tool_name == "run_command":
        cmd = str(args.get("CommandLine", ""))
        m_min = re.search(r"-DurationMinutes\s+(\d+)", cmd, re.IGNORECASE)
        if m_min:
            mins = int(m_min.group(1))
            if 0 < mins <= 1440:
                cand = max(cand, mins * 60)
        m_sec = re.search(r"-DurationSeconds\s+(\d+)", cmd, re.IGNORECASE)
        if m_sec:
            secs = int(m_sec.group(1))
            if 120 <= secs <= 86400:
                cand = max(cand, secs)
        notif = int(args.get("NotificationTimeoutSeconds", 0) or 0)
        if cand == 0 and 180 <= notif <= 86400:
            cand = notif
        if cand > 0 or bool(args.get("IsDaemon", False)):
            state["launchedBackgroundJob"] = True
    elif tool_name == "schedule":
        state["launchedBackgroundJob"] = True
        dur = int(args.get("DurationSeconds", 0) or 0)
        if 120 <= dur <= 86400:
            cand = max(cand, dur)
        cron = str(args.get("CronExpression", "")).strip()
        max_iter = int(args.get("MaxIterations", 0) or 0)
        m_cron = re.match(r"^\*/(\d+)\s+", cron)
        if m_cron and max_iter > 0:
            total = int(m_cron.group(1)) * 60 * max_iter
            if 120 <= total <= 86400:
                cand = max(cand, total)
    if cand > cur:
        state["explicitTargetSec"] = cand
        state["explicitTargetSource"] = tool_name


def has_explicit_steps(state: dict) -> bool:
    steps = state.get("steps") or []
    return any(isinstance(s, dict) and not s.get("isAutoStage", False) for s in steps)


def has_unfinished_steps(state: dict) -> bool:
    if not has_explicit_steps(state):
        return False
    steps = state.get("steps") or []
    return any(isinstance(s, dict) and not s.get("isAutoStage", False) and s.get("status") not in ("done", "skipped") for s in steps)


def should_start_new_mission(state: dict, new_input: str) -> bool:
    if int(state.get("invocationCount", 0)) == 0 and int(state.get("toolCallCount", 0)) == 0:
        return False
    if state.get("backgroundActive"):
        return False
    if has_unfinished_steps(state):
        return False
    exp_target = int(state.get("explicitTargetSec", 0))
    elapsed_sec = int(state.get("activeElapsedMs", 0)) // 1000
    if exp_target > 0 and elapsed_sec < int(exp_target * 0.90) and state.get("status") != "completed":
        return False
    prev_input = str(state.get("lastUserInput", "")).strip()
    if not new_input or new_input == prev_input:
        return False
    return True


def classify_step_category(title: str) -> str:
    low = (title or "").lower()
    if any(k in low for k in ("部署", "推送", "发布", "打包", "热更新", "deploy", "push", "publish", "release")):
        return "deployment"
    if any(k in low for k in ("语法", "教案", "试卷", "题库", "练习", "专题", "文档", "文章", "排版", "简历", "翻译", "图表", "可视化", "结论", "报告", "pdf", "docx", "ppt", "markdown", "readme", "worksheet", "grammar", "chart", "report")):
        return "content"
    if ("脚本" in low or "script" in low) and any(k in low for k in ("构建", "编写", "创建", "实现")):
        return "coding"
    if any(k in low for k in ("调研", "探索", "分析", "读取", "检索", "采集", "扫描", "research", "inspect", "explore", "analyze", "search", "read")):
        return "research"
    if any(k in low for k in ("测试", "压测", "实测", "回测", "构建", "编译", "验证", "仿真", "求解", "检查", "巡检", "test", "stress", "build", "compile", "verify", "lint", "fea", "sim")):
        return "verification"
    if any(k in low for k in ("编写", "实现", "修改", "重构", "升级", "创建", "设计", "开发", "初始化", "implement", "write", "edit", "refactor", "upgrade", "create", "author", "scaffold")):
        return "coding"
    return "default"


def translate_category(cat: str) -> str:
    return {"content": "文档生成", "research": "调研探索", "coding": "编码实现", "verification": "构建测试", "deployment": "部署发布"}.get(cat, "通用执行")


def category_prior_mean(cat: str, ewma: dict) -> float:
    defaults = {"content": 22.0, "research": 18.0, "coding": 35.0, "verification": 45.0, "deployment": 28.0, "default": 25.0}
    return float(ewma.get(f"cat:{cat}", defaults.get(cat, 25.0)))


def update_ewma(ewma: dict, key: str, sample_sec: float) -> None:
    if not (0.05 < sample_sec <= 3600.0):
        return
    alpha = 0.3
    prev = ewma.get(key)
    ewma[key] = round(alpha * sample_sec + (1.0 - alpha) * float(prev), 3) if prev is not None else round(sample_sec, 3)


def attribute_to_active_step(state: dict, field: str, dur_ms: int, sub_phase: str, is_err: bool) -> None:
    for s in state.get("steps") or []:
        if isinstance(s, dict) and s.get("status") == "in_progress":
            s[field] = int(s.get(field, 0)) + dur_ms
            if field != "llmMs":
                s["toolCalls"] = int(s.get("toolCalls", 0)) + 1
            if is_err:
                s["errorCount"] = int(s.get("errorCount", 0)) + 1
            s["currentSubPhase"] = sub_phase
            break


def ingest_update_steps(state: dict, args: dict, ewma: dict, ts: int) -> None:
    raw_steps = (args or {}).get("steps")
    if not isinstance(raw_steps, list):
        return
    prev_map = {s.get("title"): s for s in state.get("steps", []) if isinstance(s, dict) and s.get("title")}
    normalized = []
    for item in raw_steps:
        if not isinstance(item, dict):
            continue
        title = str(item.get("title", "Step"))
        status = str(item.get("status", "pending"))
        cat = classify_step_category(title)
        old = prev_map.get(title, {})
        started = int(old.get("startedAtMs", 0))
        dur = int(old.get("durationMs", 0))
        llm_ms = int(old.get("llmMs", 0))
        core_ms = int(old.get("coreToolMs", 0))
        cmd_ms = int(old.get("cmdMs", 0))
        plg_ms = int(old.get("pluginMs", 0))
        err_cnt = int(old.get("errorCount", 0))
        t_calls = int(old.get("toolCalls", 0))
        sub = old.get("currentSubPhase") or ("已完成" if status == "done" else ("准备执行" if status == "in_progress" else "待执行"))

        if status == "in_progress" and started == 0:
            started = ts
        elif status in ("done", "skipped") and dur == 0:
            tracked = llm_ms + core_ms + cmd_ms + plg_ms
            wall = max(0, min(BG_GAP_CAP_MS, ts - started)) if started > 0 else 0
            dur = max(tracked, wall)
            sub = "已完成"
            if status == "done" and 1500 <= dur <= 600_000:
                update_ewma(ewma, f"cat:{cat}", dur / 1000.0)

        normalized.append({
            "title": title,
            "status": status,
            "category": cat,
            "categoryLabel": translate_category(cat),
            "startedAtMs": started,
            "durationMs": dur,
            "llmMs": llm_ms,
            "coreToolMs": core_ms,
            "cmdMs": cmd_ms,
            "pluginMs": plg_ms,
            "errorCount": err_cnt,
            "toolCalls": t_calls,
            "currentSubPhase": sub,
        })
    state["steps"] = normalized


def update_baseline(state: dict, c_min: int, c_max: int, rank: int, source: str) -> None:
    if rank > int(state.get("baselineRank", 0)) or int(state.get("initialTotalMinSec", 0)) <= 0:
        state["initialTotalMinSec"] = max(5, c_min)
        state["initialTotalMaxSec"] = max(c_min + 5, c_max)
        state["baselineRank"] = rank
        state["baselineSource"] = source


def recompute_eta(state: dict, ewma: dict, ts: int, ml: dict | None = None) -> None:
    elapsed_sec = int(state.get("activeElapsedMs", 0)) / 1000.0
    elap_int = round(elapsed_sec)
    exp_target = int(state.get("explicitTargetSec", 0))
    consec_err = int(state.get("consecutiveErrors", 0))
    ml_samples = int((ml or {}).get("promptSampleCount", 0) or 0)

    if state.get("status") == "completed":
        init_min = int(state.get("initialTotalMinSec", 0)) or elap_int
        init_max = int(state.get("initialTotalMaxSec", 0)) or elap_int
        state["eta"] = {
            "progressPercent": 100,
            "elapsedSec": elap_int,
            "etaMinSec": 0,
            "etaMaxSec": 0,
            "totalMinSec": elap_int,
            "totalMaxSec": elap_int,
            "initialTotalMinSec": init_min,
            "initialTotalMaxSec": init_max,
            "explicitTargetSec": exp_target,
            "confidence": "high",
            "mode": "completed",
            "phaseLabel": "整场任务已完成",
            "localStageSummary": "全部阶段已执行完毕",
            "progressBar": render_bar(100),
        }
        return

    steps = state.get("steps") or []
    if steps and has_explicit_steps(state):
        comp_actual, comp_expected, done_cnt = 0.0, 0.0, 0
        total_cnt = len(steps)
        for s in steps:
            if s.get("status") in ("done", "skipped"):
                done_cnt += 1
                d_sec = int(s.get("durationMs", 0)) / 1000.0
                if d_sec > 1.0:
                    comp_actual += d_sec
                    comp_expected += category_prior_mean(s.get("category", "default"), ewma)

        raw_vel = (comp_actual / comp_expected) if (comp_expected > 5.0 and comp_actual > 1.0) else 1.0
        velocity = max(0.6, min(1.85, 0.55 * raw_vel + 0.45))
        rem_mean, rem_p80, w_done, w_total, raw_sum = 0.0, 0.0, 0.0, 0.0, 0.0
        active_title, active_cat, active_sub, active_loc, active_exp = "", "", "", 0, 0

        for s in steps:
            st = s.get("status", "pending")
            raw_p = category_prior_mean(s.get("category", "default"), ewma)
            raw_sum += raw_p
            p_mean = raw_p * velocity
            p_p80 = p_mean * 1.45
            exp_int = max(3, round(p_mean))
            s["expectedSec"] = exp_int
            w_total += p_mean
            if st in ("done", "skipped"):
                w_done += p_mean
            elif st == "in_progress":
                tracked_s = (int(s.get("llmMs", 0)) + int(s.get("coreToolMs", 0)) + int(s.get("cmdMs", 0)) + int(s.get("pluginMs", 0))) / 1000.0
                wall_s = min(elapsed_sec, max(0.0, (ts - int(s.get("startedAtMs", ts))) / 1000.0))
                st_elap = max(tracked_s, wall_s)
                if not active_title:
                    active_title = s.get("title", "")
                    active_cat = s.get("categoryLabel", "步骤")
                    active_sub = s.get("currentSubPhase", "执行中")
                    active_loc = round(st_elap)
                    active_exp = exp_int
                s_diff = p_mean - st_elap
                s_tau = max(1.0, p_mean * 0.10)
                s_soft = 0.5 * (s_diff + (s_diff * s_diff + 4.0 * s_tau * s_tau) ** 0.5)
                s_tail = min(45.0, (st_elap - p_mean) * 0.22) if st_elap > p_mean else 0.0
                cur_rem = max(1.0, s_soft + s_tail)
                rem_mean += cur_rem
                rem_p80 += max(cur_rem * 1.35, p_p80 - st_elap * 0.5)
                w_done += min(p_mean * 0.92, st_elap)
            else:
                rem_mean += p_mean
                rem_p80 += p_p80

        if consec_err > 0:
            retry_add = max(4.0, min(20.0, (active_exp or 16.0) * 0.55))
            rem_mean += retry_add * consec_err
            rem_p80 += retry_add * 1.8 * consec_err
        step_pct = max(5, min(95, round((w_done / max(0.1, w_total)) * 100)))

        if exp_target > 0:
            update_baseline(state, round(exp_target * 0.96), round(exp_target * 1.06), 3, "explicit_target")
            t_rem = (exp_target - elapsed_sec) if elapsed_sec < exp_target else max(15.0, (elapsed_sec - exp_target) * 0.15)
            if t_rem > rem_mean:
                rem_mean = t_rem
        else:
            update_baseline(state, max(10, round(raw_sum * 0.89)), max(16, round(raw_sum * 1.14)), 2, "steps")

        rem_point = max(1, round(rem_mean))
        half_low = min(90, max(1, round(rem_mean * (0.03 if exp_target > 0 else 0.06))))
        half_high = min(120, max(2, round(rem_mean * (0.045 if exp_target > 0 else 0.075) + consec_err * 10.0)))
        eta_min = max(1, rem_point - half_low)
        eta_max = max(eta_min + 2, rem_point + half_high)
        tot_point = elap_int + rem_point
        tot_min, tot_max = elap_int + eta_min, elap_int + eta_max
        time_pct = round((elapsed_sec / max(1.0, tot_point)) * 100)
        final_pct = round(0.58 * time_pct + 0.42 * step_pct) if exp_target == 0 else round(0.68 * time_pct + 0.32 * step_pct)
        step_cap = min(95, max(round(((done_cnt + 0.88) / max(1, total_cnt)) * 100), step_pct + 7)) if (exp_target == 0 and total_cnt >= 2 and done_cnt < total_cnt) else 96
        final_pct = max(2, min(step_cap, final_pct))
        prev_eta_obj = state.get("eta") or {}
        prev_tot_steps = int(prev_eta_obj.get("totalSteps", 0) or 0)
        prev_pct = int(prev_eta_obj.get("progressPercent", 0)) if (0 < prev_tot_steps and total_cnt <= prev_tot_steps) else 0
        if prev_pct < 100 and final_pct < prev_pct <= final_pct + 6 and prev_pct < step_cap:
            final_pct = prev_pct

        phase = f"{min(total_cnt, done_cnt + 1)}/{total_cnt} · {active_title}" if active_title else f"已完成 {done_cnt}/{total_cnt} 步"
        local_sum = f"{active_cat} · {active_sub} · 本步已用 {format_duration(active_loc)} / 预计 ~{format_duration(active_exp)}" if active_title else f"已完成 {done_cnt}/{total_cnt} 个阶段"
        state["eta"] = {
            "progressPercent": final_pct,
            "stepProgressPercent": step_pct,
            "elapsedSec": elap_int,
            "etaPointSec": rem_point,
            "etaMinSec": eta_min,
            "etaMaxSec": eta_max,
            "totalPointSec": tot_point,
            "totalMinSec": tot_min,
            "totalMaxSec": tot_max,
            "initialTotalMinSec": int(state.get("initialTotalMinSec", tot_min)),
            "initialTotalMaxSec": int(state.get("initialTotalMaxSec", tot_max)),
            "baselineSource": state.get("baselineSource", "steps"),
            "explicitTargetSec": exp_target,
            "confidence": "high" if (exp_target > 0 or (done_cnt >= 2 and consec_err == 0)) else "medium",
            "velocityFactor": round(velocity, 2),
            "doneSteps": done_cnt,
            "totalSteps": total_cnt,
            "mode": "target_anchored_steps" if exp_target > 0 else "step_weighted",
            "phaseLabel": phase,
            "localStageSummary": local_sum,
            "progressBar": render_bar(final_pct),
        }
        return

    model_name = state.get("modelName", "auto")
    prompt_low = str(state.get("lastUserInput", "")).lower()
    meta_tools = {"update_focus", "update_steps", "send_message", "manage_task", "manage_subagents"}
    real_recent = [t for t in (state.get("recentTools") or []) if t not in meta_tools and not str(t).startswith("mcp_task-eta_")]
    has_edit_tools = any(t in ("edit_file", "write_file") for t in real_recent)
    has_code_tools = has_edit_tools or ("run_command" in real_recent)
    has_read_tools = len(real_recent) > 0
    heavy_kw = any(k in prompt_low for k in ("压测", "重构", "升级", "推送", "部署", "发布", "多轮", "热更新"))
    quick_kw = any(k in prompt_low for k in ("画一个", "画个", "小垫片", "尽快", "快速", "简单", "生成一个", "速查", "文档", "指南"))
    is_mech = any(k in prompt_low for k in ("小垫片", "垫片", "外径", "内径", "倒角")) and any(k in prompt_low for k in ("mm", "step", "stl", "尽快", "快速"))
    is_vis = (not is_mech) and (state.get("detectedSkillWorkflow") == "generative_visual" or any(k in prompt_low for k in ("画一个", "画一只", "画一幅", "画个", "绘制", "插画", "动画", "交互式", "看板", "svg", "canvas")))
    if is_vis:
        archetype = "generative_visual"
    elif has_code_tools:
        archetype = "quick_make" if (not heavy_kw and len(real_recent) <= 6) else "code_build"
    elif quick_kw and not heavy_kw:
        archetype = "quick_make"
    elif any(k in prompt_low for k in ("修改", "修复", "开发", "实现", "编译", "构建", "推送", "开始", "继续", "画", "生成", "fix", "implement", "build", "deploy")):
        archetype = "code_build" if heavy_kw else "quick_make"
    else:
        archetype = "inspect_audit" if has_read_tools else "qa_plan"
    arch_default = 148.0 if archetype == "generative_visual" else (152.0 if archetype == "code_build" else (68.0 if archetype == "quick_make" else (64.0 if archetype == "inspect_audit" else 54.0)))
    ewma_turn = float(ewma.get(f"turn_{archetype}:{model_name}", arch_default))
    px = extract_prompt_features(
        ewma_turn,
        str(state.get("lastUserInput", "")),
        int(state.get("cumulativeSessionSteps", 0) or 0),
        float(state.get("prevMissionElapsedSec", 0) or 0),
        model_name,
    )
    ml_w = list((ml or {}).get("promptWeights") or DEFAULT_PROMPT_W)
    ml_pred = ml_predict_sec(ml_w if len(ml_w) == ML_DIM else DEFAULT_PROMPT_W, px)
    blended_turn = (0.82 * ml_pred + 0.18 * ewma_turn) if ml_samples >= 5 else ewma_turn
    exp_turn = float(exp_target) if exp_target > 0 else blended_turn
    diff = exp_turn - elapsed_sec
    tau = max(6.0, exp_turn * 0.035) if exp_target > 0 else max(1.8, exp_turn * 0.085)
    soft_rem = 0.5 * (diff + (diff * diff + 4.0 * tau * tau) ** 0.5)
    tail = max(0.0, elapsed_sec - exp_turn * 0.85) * (0.12 if exp_target > 0 else 0.52) if elapsed_sec > exp_turn * 0.85 else 0.0
    err_add = max(5.0, min(25.0, exp_turn * 0.28)) * consec_err if consec_err > 0 else 0.0
    awaiting_deliv = (exp_target == 0) and (archetype in ("generative_visual", "code_build", "quick_make")) and not has_edit_tools and ("run_command" not in real_recent)
    rem_mean = max(22.0 if awaiting_deliv else 2.0, soft_rem + tail + err_add)

    if exp_target > 0:
        update_baseline(state, round(exp_target * 0.96), round(exp_target * 1.05), 3, "explicit_target")
    else:
        update_baseline(state, max(8, round(exp_turn * 0.93)), max(14, round(exp_turn * 1.08)), 1, archetype)

    rem_point = max(1, round(rem_mean))
    half_low = min(75, max(1, round(rem_mean * (0.03 if exp_target > 0 else 0.06))))
    half_high = min(90, max(2, round(rem_mean * (0.045 if exp_target > 0 else 0.075) + consec_err * 10.0)))
    eta_min = max(1, rem_point - half_low)
    eta_max = max(eta_min + 2, rem_point + half_high)
    tot_point = elap_int + rem_point
    tot_min, tot_max = elap_int + eta_min, elap_int + eta_max
    pct = max(2, min(95, round((elapsed_sec / max(1.0, tot_point)) * 100)))
    prev_eta_fb = state.get("eta") or {}
    prev_fb_pct = int(prev_eta_fb.get("progressPercent", 0)) if int(prev_eta_fb.get("totalSteps", 0) or 0) == 0 else 0
    if prev_fb_pct < 100 and pct < prev_fb_pct <= pct + 6 and prev_fb_pct < 95:
        pct = prev_fb_pct
    state["eta"] = {
        "progressPercent": pct,
        "elapsedSec": elap_int,
        "etaPointSec": rem_point,
        "etaMinSec": eta_min,
        "etaMaxSec": eta_max,
        "totalPointSec": tot_point,
        "totalMinSec": tot_min,
        "totalMaxSec": tot_max,
        "initialTotalMinSec": int(state.get("initialTotalMinSec", tot_min)),
        "initialTotalMaxSec": int(state.get("initialTotalMaxSec", tot_max)),
        "baselineSource": state.get("baselineSource", archetype),
        "explicitTargetSec": exp_target,
        "confidence": "high" if ml_samples >= 20 else "medium",
        "mode": "target_anchored_survival" if exp_target > 0 else ("supervised_bayesian_prompt" if ml_samples >= 5 else "trajectory_survival"),
        "mlActive": ml_samples >= 5,
        "mlSampleCount": ml_samples,
        "mlPredTotalSec": round(ml_pred),
        "phaseLabel": "规划与推理期" if archetype == "qa_plan" else "动态轨迹估算中",
        "localStageSummary": "当前动作: " + str(state.get("currentActivity", "执行中")),
        "progressBar": render_bar(pct),
    }


def main() -> int:
    try:
        raw = sys.stdin.read()
        if not raw.strip():
            print("{}")
            return 0
        payload = json.loads(raw)
    except Exception:
        print("{}")
        return 0

    evt = str(payload.get("hookEventName", ""))
    try:
        ts = now_ms()
        conv_id = sanitize_id(str(payload.get("conversationId", "default")))
        model_name = str(payload.get("modelName", "auto"))
        last_input = str(payload.get("lastUserInput", "")).strip()
        data_dir = resolve_data_dir()
        state_dir, hist_dir, ext_dir = data_dir / "state", data_dir / "history", data_dir / "external_progress"
        for d in (state_dir, hist_dir, ext_dir):
            d.mkdir(parents=True, exist_ok=True)

        state_path, ewma_path, ml_path = state_dir / f"{conv_id}.json", hist_dir / "ewma.json", hist_dir / "ml_model.json"
        ewma, state, ml = load_json(ewma_path), load_json(state_path), load_json(ml_path)

        if not state or evt == "SessionStart":
            t_sec = parse_explicit_target_seconds(last_input)
            state = {
                "conversationId": conv_id,
                "modelName": model_name,
                "startedAtMs": ts,
                "missionStartedAtMs": ts,
                "turnStartedAtMs": ts,
                "updatedAtMs": ts,
                "activeElapsedMs": 0,
                "agentActiveMs": 0,
                "backgroundElapsedMs": 0,
                "backgroundActive": False,
                "status": "running",
                "currentActivity": "初始化任务",
                "invocationCount": 0,
                "toolCallCount": 0,
                "llmTotalMs": 0,
                "toolTotalMs": 0,
                "errorCount": 0,
                "consecutiveErrors": 0,
                "explicitTargetSec": t_sec,
                "explicitTargetSource": "user_prompt" if t_sec > 0 else "",
                "initialTotalMinSec": 0,
                "initialTotalMaxSec": 0,
                "baselineRank": 0,
                "baselineSource": "",
                "lastUserInput": last_input,
                "pluginBreakdownMs": {},
                "steps": [],
                "recentTools": [],
                "lastRenderedMilestoneKey": "",
            }

        inv_num = int(payload.get("invocationNum", 0))
        if evt == "PreInvocation" and inv_num == 0:
            if should_start_new_mission(state, last_input):
                prev_cum = int(state.get("cumulativeSessionSteps", 0) or 0) + int(state.get("invocationCount", 0) or 0) + int(state.get("toolCallCount", 0) or 0)
                prev_dur = min(260, int(state.get("activeElapsedMs", 0) or 0) // 1000)
                if prev_dur >= 4:
                    state["prevMissionElapsedSec"] = prev_dur
                state["cumulativeSessionSteps"] = prev_cum
                state.update({
                    "missionStartedAtMs": ts, "turnStartedAtMs": ts,
                    "activeElapsedMs": 0, "agentActiveMs": 0, "backgroundElapsedMs": 0,
                    "llmTotalMs": 0, "toolTotalMs": 0, "invocationCount": 0, "toolCallCount": 0,
                    "errorCount": 0, "consecutiveErrors": 0, "backgroundActive": False,
                    "status": "running", "steps": [], "pluginBreakdownMs": {},
                    "explicitTargetSec": 0, "explicitTargetSource": "",
                    "initialTotalMinSec": 0, "initialTotalMaxSec": 0, "baselineRank": 0,
                    "lastRenderedMilestoneKey": "", "lastUserInput": last_input,
                })
            else:
                if state.get("status") in ("completed", "background_running", "paused_unfinished"):
                    state["status"] = "running"
                if last_input:
                    state["lastUserInput"] = last_input

        if last_input:
            p_target = parse_explicit_target_seconds(last_input)
            if p_target > int(state.get("explicitTargetSec", 0)):
                state["explicitTargetSec"] = p_target
                state["explicitTargetSource"] = "user_prompt"

        delta = max(0, ts - int(state.get("updatedAtMs", ts)))
        prev_status = str(state.get("status", "idle"))
        if prev_status in ("running", "retrying") and not (evt == "PreInvocation" and inv_num == 0):
            if delta <= BG_GAP_CAP_MS:
                state["activeElapsedMs"] = int(state.get("activeElapsedMs", 0)) + delta
                state["agentActiveMs"] = int(state.get("agentActiveMs", 0)) + delta
        elif state.get("backgroundActive") and prev_status == "background_running" and delta <= BG_GAP_CAP_MS:
            state["activeElapsedMs"] = int(state.get("activeElapsedMs", 0)) + delta
            state["backgroundElapsedMs"] = int(state.get("backgroundElapsedMs", 0)) + delta
            attribute_to_active_step(state, "cmdMs", delta, "后台长任务执行", False)
        state["updatedAtMs"] = ts
        state["modelName"] = model_name

        out = {}
        if evt == "PreInvocation":
            state["invocationCount"] = int(state.get("invocationCount", 0)) + 1
            state["currentInvocationStartMs"] = ts
            state["currentActivity"] = "LLM 思考与规划中"
            recompute_eta(state, ewma, ts, ml)

            eta = state.get("eta", {})
            elap_s = int(state.get("activeElapsedMs", 0)) // 1000
            m_key = f"step:{eta.get('doneSteps', 0)}/{eta.get('totalSteps', 0)}" if (int(eta.get("totalSteps", 0)) > 0 and inv_num > 0) else (f"time:{elap_s // 45}" if elap_s >= 45 else "")
            if m_key and m_key != state.get("lastRenderedMilestoneKey"):
                state["lastRenderedMilestoneKey"] = m_key
                conf_map = {"high": "高", "medium": "中", "low": "低"}
                icon = "⚠️" if state.get("status") == "retrying" else "⏳"
                md = (
                    f"{icon} **整场任务总进度** `{eta['progressBar']}` **{eta['progressPercent']}%** ｜ "
                    f"**预计总耗时** **~{format_duration(eta['totalMinSec'])}–{format_duration(eta['totalMaxSec'])}** "
                    f"*(初始基线 ~{format_duration(eta['initialTotalMinSec'])}–{format_duration(eta['initialTotalMaxSec'])})* · "
                    f"**已耗时** **{format_duration(elap_s)}** · "
                    f"**总剩余** **~{format_duration(eta['etaMinSec'])}–{format_duration(eta['etaMaxSec'])}**\n"
                    f"↳ **当前阶段** ({eta['phaseLabel']}) · {eta.get('localStageSummary', '')} · "
                    f"置信度: **{conf_map.get(eta.get('confidence'), '中')}**"
                )
                out = {"injectSteps": [{"systemMessage": {"systemMessage": "", "metadata": {"user_markdown": md}}}]}

        elif evt == "PostInvocation":
            inv_start = int(state.get("currentInvocationStartMs", 0))
            if inv_start > 0:
                dur = max(0, min(BG_GAP_CAP_MS, ts - inv_start))
                state["llmTotalMs"] = int(state.get("llmTotalMs", 0)) + dur
                bd = state.setdefault("pluginBreakdownMs", {})
                bd["LLM Thinking"] = int(bd.get("LLM Thinking", 0)) + dur
                attribute_to_active_step(state, "llmMs", dur, "LLM 推理回复", False)
                update_ewma(ewma, f"model:{model_name}", dur / 1000.0)
                state["currentInvocationStartMs"] = 0
            recompute_eta(state, ewma, ts, ml)

        elif evt == "PreToolUse":
            inv_start = int(state.get("currentInvocationStartMs", 0))
            if inv_start > 0:
                llm_dur = max(0, min(BG_GAP_CAP_MS, ts - inv_start))
                state["llmTotalMs"] = int(state.get("llmTotalMs", 0)) + llm_dur
                bd = state.setdefault("pluginBreakdownMs", {})
                bd["LLM Thinking"] = int(bd.get("LLM Thinking", 0)) + llm_dur
                attribute_to_active_step(state, "llmMs", llm_dur, "LLM 推理规划", False)
                update_ewma(ewma, f"model:{model_name}", llm_dur / 1000.0)
                state["currentInvocationStartMs"] = 0

            tc = payload.get("toolCall") or {}
            t_id = str(tc.get("id", "default_id"))
            t_name = str(tc.get("name", "unknown_tool"))
            t_args = tc.get("args") or {}
            state["toolCallCount"] = int(state.get("toolCallCount", 0)) + 1
            state["currentToolName"] = t_name
            state["currentToolStartMs"] = ts
            in_flight = state.setdefault("inFlightTools", {})
            in_flight[t_id] = ts
            state["currentActivity"] = f"调用工具: {t_name}"
            inspect_tool_for_explicit_target(state, t_name, t_args)
            if t_name == "update_focus" and isinstance(t_args, dict):
                f_str = str(t_args.get("focus", "")).strip()
                if f_str:
                    state["focusTitle"] = f_str
                    if not str(state.get("lastUserInput", "")).strip():
                        state["lastUserInput"] = f_str
            if t_name == "update_steps":
                ingest_update_steps(state, t_args, ewma, ts)
            recompute_eta(state, ewma, ts, ml)
            out = {"decision": "allow"}

        elif evt == "PostToolUse":
            tc = payload.get("toolCall") or {}
            t_id = str(tc.get("id", "default_id"))
            t_name = str(tc.get("name", state.get("currentToolName", "unknown_tool")))
            t_args = tc.get("args") or {}
            in_flight = state.setdefault("inFlightTools", {})
            t_start = int(in_flight.pop(t_id, state.get("currentToolStartMs", ts)) or ts)
            dur = max(0, min(BG_GAP_CAP_MS, ts - t_start))
            has_err = bool(payload.get("error"))
            if t_name != "schedule":
                state["toolTotalMs"] = int(state.get("toolTotalMs", 0)) + dur
                field = "cmdMs" if t_name == "run_command" else ("pluginMs" if (t_name.startswith("mcp_") or t_name in ("invoke_subagent", "run_workflow")) else "coreToolMs")
                sub = "报错修复重试" if has_err else ("终端命令执行" if field == "cmdMs" else ("插件与子代理协同" if field == "pluginMs" else "文件与上下文工具"))
                attribute_to_active_step(state, field, dur, sub, has_err)
            if has_err:
                state["errorCount"] = int(state.get("errorCount", 0)) + 1
                state["consecutiveErrors"] = int(state.get("consecutiveErrors", 0)) + 1
                state["status"] = "retrying"
            else:
                state["consecutiveErrors"] = 0
                state["status"] = "running"
            if t_name == "update_steps":
                ingest_update_steps(state, t_args, ewma, ts)
            recompute_eta(state, ewma, ts, ml)

        elif evt == "Stop":
            reason = str(payload.get("terminationReason", "NO_TOOL_CALL"))
            fully_idle = bool(payload.get("fullyIdle", True))
            launched_bg = bool(state.get("launchedBackgroundJob", False))
            state["terminationReason"] = reason
            state["currentInvocationStartMs"] = 0
            state["currentToolStartMs"] = 0
            state["inFlightTools"] = {}

            if reason in ("USER_CANCELED", "ERROR") or reason.startswith("MAX_"):
                state["backgroundActive"] = False
                state["launchedBackgroundJob"] = False
                state["status"] = "canceled" if reason == "USER_CANCELED" else "stopped_error"
                state["currentActivity"] = "已由用户手动停止" if reason == "USER_CANCELED" else f"异常终止: {reason}"
            elif not fully_idle and launched_bg:
                state["backgroundActive"] = True
                state["status"] = "background_running"
                state["currentActivity"] = "后台任务 / 定时巡检持续运行中"
            elif has_unfinished_steps(state):
                state["backgroundActive"] = False
                state["status"] = "paused_unfinished"
                state["currentActivity"] = "阶段暂停（等待下一步指令）"
            else:
                state["backgroundActive"] = False
                state["launchedBackgroundJob"] = False
                state["status"] = "completed"
                state["currentActivity"] = "整场任务已完成"
                actual_sec = max(1, round(int(state.get("activeElapsedMs", 1000)) / 1000.0))
                if int(state.get("explicitTargetSec", 0)) == 0:
                    has_code = any(t in ("edit_file", "write_file", "run_command") for t in (state.get("recentTools") or []))
                    done_arch = "code_build" if (has_code or has_explicit_steps(state)) else ("inspect_audit" if int(state.get("toolCallCount", 0)) > 0 else "qa_plan")
                    update_ewma(ewma, f"turn_{done_arch}:{model_name}", float(actual_sec))
                    anc_done = float(ewma.get(f"turn_{done_arch}:{model_name}", 65.0))
                    px_done = extract_prompt_features(
                        anc_done,
                        str(state.get("lastUserInput", "")),
                        int(state.get("cumulativeSessionSteps", 0) or 0),
                        float(state.get("prevMissionElapsedSec", 0) or 0),
                        model_name,
                    )
                    ml_rls_update(ml, px_done, float(actual_sec))
                    save_json_atomic(ml_path, ml)
                init_min = int(state.get("initialTotalMinSec", 0) or 0)
                init_max = int(state.get("initialTotalMaxSec", 0) or 0)
                if init_min > 0 or init_max > 0:
                    init_mid = (init_min + init_max) / 2.0
                    ape = round((abs(init_mid - actual_sec) / max(1.0, float(actual_sec))) * 100.0, 1)
                    acc = round((min(init_mid, float(actual_sec)) / max(1.0, init_mid, float(actual_sec))) * 100.0, 1)
                    raw_title = " ".join(str(state.get("lastUserInput", "")).split())
                    if len(raw_title) > 28:
                        raw_title = raw_title[:28] + "…"
                    entry = {
                        "timestampMs": ts,
                        "conversationId": conv_id,
                        "taskTitle": raw_title,
                        "modelName": model_name,
                        "baselineSource": str(state.get("baselineSource", "")),
                        "actualTotalSec": actual_sec,
                        "initialTotalMinSec": init_min,
                        "initialTotalMaxSec": init_max,
                        "initialMidSec": round(init_mid, 1),
                        "withinBaselineRange": (init_min <= actual_sec <= init_max),
                        "midApePercent": ape,
                        "accuracyPct": acc,
                        "llmSec": round(int(state.get("llmTotalMs", 0)) / 1000.0, 1),
                        "toolSec": round(int(state.get("toolTotalMs", 0)) / 1000.0, 1),
                    }
                    try:
                        with (hist_dir / "accuracy_log.jsonl").open("a", encoding="utf-8") as fp:
                            fp.write(json.dumps(entry, ensure_ascii=False) + "\n")
                    except Exception:
                        pass
            recompute_eta(state, ewma, ts, ml)
            out = {"decision": "stop"}

        save_json_atomic(state_path, state)
        save_json_atomic(ewma_path, ewma)
        save_json_atomic(state_dir / "_latest.json", {"latestConversationId": conv_id, "updatedAtMs": ts})
        print(json.dumps(out, ensure_ascii=False))
    except Exception:
        print('{"decision":"allow"}' if evt == "PreToolUse" else ('{"decision":"stop"}' if evt == "Stop" else "{}"))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
