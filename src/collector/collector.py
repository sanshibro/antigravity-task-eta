#!/usr/bin/env python3
"""
Cross-platform zero-dependency lifecycle hook collector for Antigravity Task ETA.
Supports whole-mission cumulative tracking across background wakeups, initial baseline
vs live revised total duration estimates, explicit target duration detection, and
per-step sub-phase breakdown.
"""

import json
import os
import re
import sys
import time
from pathlib import Path

IDLE_GAP_CAP_MS = 120_000
BG_GAP_CAP_MS = 14_400_000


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
    elif tool_name == "schedule":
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


def has_unfinished_steps(state: dict) -> bool:
    steps = state.get("steps") or []
    return any(isinstance(s, dict) and s.get("status") not in ("done", "skipped") for s in steps)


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
    if any(k in low for k in ("测试", "压测", "构建", "编译", "验证", "仿真", "求解", "检查", "巡检", "test", "stress", "build", "compile", "verify", "lint", "fea", "sim")):
        return "verification"
    if any(k in low for k in ("部署", "推送", "发布", "打包", "热更新", "deploy", "push", "publish", "release")):
        return "deployment"
    if any(k in low for k in ("编写", "实现", "修改", "重构", "升级", "创建", "设计", "开发", "初始化", "implement", "write", "edit", "refactor", "upgrade", "create", "author", "scaffold")):
        return "coding"
    if any(k in low for k in ("调研", "探索", "分析", "读取", "检索", "research", "inspect", "explore", "analyze", "search", "read")):
        return "research"
    return "default"


def translate_category(cat: str) -> str:
    return {"research": "调研探索", "coding": "编码实现", "verification": "构建测试", "deployment": "部署发布"}.get(cat, "通用执行")


def category_prior_mean(cat: str, ewma: dict) -> float:
    defaults = {"research": 18.0, "coding": 35.0, "verification": 45.0, "deployment": 28.0, "default": 25.0}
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


def recompute_eta(state: dict, ewma: dict, ts: int) -> None:
    elapsed_sec = int(state.get("activeElapsedMs", 0)) / 1000.0
    elap_int = round(elapsed_sec)
    exp_target = int(state.get("explicitTargetSec", 0))
    consec_err = int(state.get("consecutiveErrors", 0))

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
    if steps:
        comp_actual, comp_expected, done_cnt = 0.0, 0.0, 0
        total_cnt = len(steps)
        for s in steps:
            if s.get("status") in ("done", "skipped"):
                done_cnt += 1
                d_sec = int(s.get("durationMs", 0)) / 1000.0
                if d_sec > 1.0:
                    comp_actual += d_sec
                    comp_expected += category_prior_mean(s.get("category", "default"), ewma)

        velocity = max(0.5, min(2.5, comp_actual / comp_expected)) if (comp_expected > 5.0 and comp_actual > 1.0) else 1.0
        rem_mean, rem_p80, w_done, w_total, raw_sum = 0.0, 0.0, 0.0, 0.0, 0.0
        active_title, active_cat, active_sub, active_loc, active_exp = "", "", "", 0, 0

        for s in steps:
            st = s.get("status", "pending")
            raw_p = category_prior_mean(s.get("category", "default"), ewma)
            raw_sum += raw_p
            p_mean = raw_p * velocity
            p_p80 = p_mean * 1.85
            exp_int = max(5, round(p_mean))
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
                cur_rem = (p_mean - st_elap) if st_elap < p_mean else max(8.0, min(60.0, st_elap * 0.35))
                rem_mean += cur_rem
                rem_p80 += max(cur_rem * 1.6, p_p80 - st_elap * 0.5)
                w_done += min(p_mean * 0.88, st_elap)
            else:
                rem_mean += p_mean
                rem_p80 += p_p80

        rem_mean += 20.0 * consec_err
        rem_p80 += 45.0 * consec_err
        step_pct = max(5, min(95, round((w_done / max(0.1, w_total)) * 100)))

        if exp_target > 0:
            update_baseline(state, round(exp_target * 0.92), round(exp_target * 1.12), 3, "explicit_target")
            t_rem = (exp_target - elapsed_sec) if elapsed_sec < exp_target else max(15.0, (elapsed_sec - exp_target) * 0.15)
            if t_rem > rem_mean:
                rem_mean = t_rem
                rem_p80 = max(rem_p80, t_rem * 1.15 + consec_err * 45.0)
        else:
            update_baseline(state, max(10, round(raw_sum * 0.85)), max(20, round(raw_sum * 1.85)), 2, "steps")

        eta_min = max(5, round(rem_mean * (0.94 if exp_target > 0 else 0.85)))
        eta_max = max(eta_min + 5, round(rem_p80))
        tot_min, tot_max = elap_int + eta_min, elap_int + eta_max
        final_pct = step_pct
        if exp_target > 0:
            time_pct = round((elapsed_sec / max(1.0, elapsed_sec + rem_mean)) * 100)
            final_pct = max(5, min(96, round(0.68 * time_pct + 0.32 * step_pct)))

        phase = f"{min(total_cnt, done_cnt + 1)}/{total_cnt} · {active_title}" if active_title else f"已完成 {done_cnt}/{total_cnt} 步"
        local_sum = f"{active_cat} · {active_sub} · 本步已用 {format_duration(active_loc)} / 预计 ~{format_duration(active_exp)}" if active_title else f"已完成 {done_cnt}/{total_cnt} 个阶段"
        state["eta"] = {
            "progressPercent": final_pct,
            "stepProgressPercent": step_pct,
            "elapsedSec": elap_int,
            "etaMinSec": eta_min,
            "etaMaxSec": eta_max,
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
    exp_turn = float(exp_target) if exp_target > 0 else float(ewma.get(f"turn_total:{model_name}", 75.0))
    rem_mean = (exp_turn - elapsed_sec) if elapsed_sec < exp_turn * 0.88 else max(12.0, elapsed_sec * (0.15 if exp_target > 0 else 0.4))
    rem_p80 = (rem_mean * 1.15 if exp_target > 0 else rem_mean * 1.9) + consec_err * 35.0
    if exp_target > 0:
        update_baseline(state, round(exp_target * 0.92), round(exp_target * 1.12), 3, "explicit_target")
    else:
        update_baseline(state, max(15, round(exp_turn * 0.8)), max(30, round(exp_turn * 1.85)), 1, "unstructured")

    pct = max(6, min(92, round((elapsed_sec / max(1.0, elapsed_sec + rem_mean)) * 100)))
    eta_min = max(5, round(rem_mean * (0.94 if exp_target > 0 else 0.8)))
    eta_max = max(eta_min + 5, round(rem_p80))
    tot_min, tot_max = elap_int + eta_min, elap_int + eta_max
    state["eta"] = {
        "progressPercent": pct,
        "elapsedSec": elap_int,
        "etaMinSec": eta_min,
        "etaMaxSec": eta_max,
        "totalMinSec": tot_min,
        "totalMaxSec": tot_max,
        "initialTotalMinSec": int(state.get("initialTotalMinSec", tot_min)),
        "initialTotalMaxSec": int(state.get("initialTotalMaxSec", tot_max)),
        "baselineSource": state.get("baselineSource", "unstructured"),
        "explicitTargetSec": exp_target,
        "confidence": "medium" if exp_target > 0 else "low",
        "mode": "target_anchored_survival" if exp_target > 0 else "trajectory_survival",
        "phaseLabel": "动态轨迹估算中",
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

        state_path, ewma_path = state_dir / f"{conv_id}.json", hist_dir / "ewma.json"
        ewma, state = load_json(ewma_path), load_json(state_path)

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
            recompute_eta(state, ewma, ts)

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
            recompute_eta(state, ewma, ts)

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
            if t_name == "update_steps":
                ingest_update_steps(state, t_args, ewma, ts)
            recompute_eta(state, ewma, ts)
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
            recompute_eta(state, ewma, ts)

        elif evt == "Stop":
            fully_idle = bool(payload.get("fullyIdle", True))
            state["backgroundActive"] = not fully_idle
            if not fully_idle:
                state["status"] = "background_running"
                state["currentActivity"] = "后台任务 / 定时巡检持续运行中"
            elif has_unfinished_steps(state):
                state["status"] = "paused_unfinished"
                state["currentActivity"] = "阶段暂停（等待下一步指令）"
            else:
                state["status"] = "completed"
                state["currentActivity"] = "整场任务已完成"
                if int(state.get("explicitTargetSec", 0)) == 0:
                    update_ewma(ewma, f"turn_total:{model_name}", max(1.0, int(state.get("activeElapsedMs", 1000)) / 1000.0))
            recompute_eta(state, ewma, ts)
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
