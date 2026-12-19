#!/usr/bin/env python3
"""
Cross-platform zero-dependency lifecycle hook collector for Antigravity Task ETA.
Reads camelCase protojson hook payloads from stdin, updates progressive ETA state,
and emits strict protojson responses on stdout (<15ms).
"""

import json
import os
import re
import sys
import time
from pathlib import Path

IDLE_GAP_CAP_MS = 120_000


def now_ms() -> int:
    return int(time.time() * 1000)


def sanitize_id(raw: str) -> str:
    cleaned = re.sub(r"[^A-Za-z0-9_-]", "", raw or "")
    return cleaned or "default"


def resolve_data_dir(artifact_dir: str) -> Path:
    plugin_data = os.environ.get("PLUGIN_DATA", "").strip()
    if plugin_data:
        return Path(plugin_data)
    if artifact_dir:
        return Path(artifact_dir) / "scratch" / "task-eta"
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
    if sec < 60:
        return f"{sec}s"
    m, s = divmod(sec, 60)
    return f"{m}m {s}s" if s else f"{m}m"


def classify_step_category(title: str) -> str:
    low = (title or "").lower()
    if any(k in low for k in ("测试", "构建", "编译", "验证", "仿真", "求解", "检查", "test", "build", "compile", "verify", "lint", "fea", "sim")):
        return "verification"
    if any(k in low for k in ("部署", "推送", "发布", "打包", "deploy", "push", "publish", "release")):
        return "deployment"
    if any(k in low for k in ("编写", "实现", "修改", "重构", "创建", "设计", "开发", "初始化", "implement", "write", "edit", "refactor", "create", "author", "scaffold")):
        return "coding"
    if any(k in low for k in ("调研", "探索", "分析", "读取", "检索", "research", "inspect", "explore", "analyze", "search", "read")):
        return "research"
    return "default"


def category_prior_mean(cat: str, ewma: dict) -> float:
    defaults = {"research": 18.0, "coding": 35.0, "verification": 45.0, "deployment": 28.0, "default": 25.0}
    return float(ewma.get(f"cat:{cat}", defaults.get(cat, 25.0)))


def update_ewma(ewma: dict, key: str, sample_sec: float) -> None:
    if not (0.05 < sample_sec <= 3600.0):
        return
    alpha = 0.3
    prev = ewma.get(key)
    ewma[key] = round(alpha * sample_sec + (1.0 - alpha) * float(prev), 3) if prev is not None else round(sample_sec, 3)


def classify_bucket(tool_name: str) -> str:
    if tool_name == "run_command":
        return "Shell & Commands"
    if tool_name in ("invoke_subagent", "run_workflow"):
        return "Subagents & Workflows"
    if tool_name.startswith("mcp_"):
        rest = tool_name[4:]
        plugin = rest.split("_", 1)[0]
        return f"Plugin: {plugin}"
    return "Core Tools"


def ingest_update_steps(state: dict, args: dict, ts: int) -> None:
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
        old = prev_map.get(title, {})
        started = int(old.get("startedAtMs", 0))
        dur = int(old.get("durationMs", 0))
        if status == "in_progress" and started == 0:
            started = ts
        elif status in ("done", "skipped") and started > 0 and dur == 0:
            dur = max(0, min(IDLE_GAP_CAP_MS, ts - started))
        normalized.append({
            "title": title,
            "status": status,
            "category": classify_step_category(title),
            "startedAtMs": started,
            "durationMs": dur,
        })
    state["steps"] = normalized


def recompute_eta(state: dict, ewma: dict, ts: int) -> None:
    if state.get("status") == "completed":
        state["eta"] = {
            "progressPercent": 100,
            "etaMinSec": 0,
            "etaMaxSec": 0,
            "confidence": "high",
            "mode": "completed",
            "phaseLabel": "已完成",
            "progressBar": render_bar(100),
        }
        return

    steps = state.get("steps") or []
    consec_err = int(state.get("consecutiveErrors", 0))
    elapsed_sec = int(state.get("activeElapsedMs", 0)) / 1000.0

    if steps:
        comp_actual, comp_expected, done_cnt = 0.0, 0.0, 0
        total_cnt = len(steps)
        active_title = ""
        for s in steps:
            st = s.get("status", "pending")
            prior = category_prior_mean(s.get("category", "default"), ewma)
            if st in ("done", "skipped"):
                done_cnt += 1
                d_sec = int(s.get("durationMs", 0)) / 1000.0
                if d_sec > 1.0:
                    comp_actual += d_sec
                    comp_expected += prior

        velocity = 1.0
        if comp_expected > 5.0 and comp_actual > 1.0:
            velocity = max(0.5, min(2.5, comp_actual / comp_expected))

        rem_mean, rem_p80, w_done, w_total = 0.0, 0.0, 0.0, 0.0
        for s in steps:
            st = s.get("status", "pending")
            p_mean = category_prior_mean(s.get("category", "default"), ewma) * velocity
            p_p80 = p_mean * 1.85
            w_total += p_mean
            if st in ("done", "skipped"):
                w_done += p_mean
            elif st == "in_progress":
                if not active_title:
                    active_title = s.get("title", "")
                st_elapsed = max(0.0, (ts - int(s.get("startedAtMs", ts))) / 1000.0)
                cur_rem = (p_mean - st_elapsed) if st_elapsed < p_mean else max(8.0, st_elapsed * 0.35)
                rem_mean += cur_rem
                rem_p80 += max(cur_rem * 1.6, p_p80 - st_elapsed * 0.5)
                w_done += min(p_mean * 0.85, st_elapsed)
            else:
                rem_mean += p_mean
                rem_p80 += p_p80

        rem_mean += 20.0 * consec_err
        rem_p80 += 45.0 * consec_err
        pct = max(5, min(95, round((w_done / max(0.1, w_total)) * 100)))
        conf = "high" if (done_cnt >= 2 and consec_err == 0) else "medium"
        phase = f"{min(total_cnt, done_cnt + 1)}/{total_cnt} · {active_title}" if active_title else f"已完成 {done_cnt}/{total_cnt} 步"
        state["eta"] = {
            "progressPercent": pct,
            "etaMinSec": max(5, round(rem_mean * 0.85)),
            "etaMaxSec": max(10, round(rem_p80)),
            "confidence": conf,
            "velocityFactor": round(velocity, 2),
            "doneSteps": done_cnt,
            "totalSteps": total_cnt,
            "mode": "step_weighted",
            "phaseLabel": phase,
            "progressBar": render_bar(pct),
        }
        return

    model_name = state.get("modelName", "auto")
    expected_turn = float(ewma.get(f"turn_total:{model_name}", 75.0))
    rem_mean = (expected_turn - elapsed_sec) if elapsed_sec < expected_turn * 0.85 else max(12.0, elapsed_sec * 0.4)
    rem_p80 = rem_mean * 1.9 + consec_err * 35.0
    pct = max(8, min(90, round((elapsed_sec / max(1.0, elapsed_sec + rem_mean)) * 100)))
    phase = "动态轨迹估算中"
    conf = "low"

    ext = state.get("externalProgress")
    if isinstance(ext, dict) and "percent" in ext:
        pct = max(5, min(98, int(ext["percent"])))
        phase = str(ext.get("label", phase))
        conf = "medium"

    state["eta"] = {
        "progressPercent": pct,
        "etaMinSec": max(5, round(rem_mean * 0.8)),
        "etaMaxSec": max(15, round(rem_p80)),
        "confidence": conf,
        "mode": "trajectory_survival",
        "phaseLabel": phase,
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
        data_dir = resolve_data_dir(str(payload.get("artifactDirectoryPath", "")))
        state_dir, hist_dir, ext_dir = data_dir / "state", data_dir / "history", data_dir / "external_progress"
        for d in (state_dir, hist_dir, ext_dir):
            d.mkdir(parents=True, exist_ok=True)

        state_path = state_dir / f"{conv_id}.json"
        ewma_path = hist_dir / "ewma.json"
        ewma = load_json(ewma_path)
        state = load_json(state_path)

        if not state or evt == "SessionStart":
            state = {
                "conversationId": conv_id,
                "modelName": model_name,
                "startedAtMs": ts,
                "turnStartedAtMs": ts,
                "updatedAtMs": ts,
                "activeElapsedMs": 0,
                "status": "running",
                "currentActivity": "初始化会话",
                "invocationCount": 0,
                "toolCallCount": 0,
                "llmTotalMs": 0,
                "toolTotalMs": 0,
                "errorCount": 0,
                "consecutiveErrors": 0,
                "pluginBreakdownMs": {},
                "steps": [],
                "recentTools": [],
                "lastRenderedMilestoneKey": "",
            }

        delta = max(0, ts - int(state.get("updatedAtMs", ts)))
        if delta <= IDLE_GAP_CAP_MS and state.get("status") != "completed":
            state["activeElapsedMs"] = int(state.get("activeElapsedMs", 0)) + delta
        state["updatedAtMs"] = ts
        state["modelName"] = model_name

        ext_file = ext_dir / f"{conv_id}.json"
        if ext_file.exists():
            state["externalProgress"] = load_json(ext_file)

        out = {}
        if evt == "PreInvocation":
            inv_num = int(payload.get("invocationNum", 0))
            if inv_num == 0 and state.get("status") == "completed":
                state["turnStartedAtMs"] = ts
                state["activeElapsedMs"] = 0
                state["consecutiveErrors"] = 0
                state["status"] = "running"
                state["lastRenderedMilestoneKey"] = ""
            state["invocationCount"] = int(state.get("invocationCount", 0)) + 1
            state["currentInvocationStartMs"] = ts
            state["currentActivity"] = "LLM 思考与规划中"
            recompute_eta(state, ewma, ts)

            eta = state.get("eta", {})
            elapsed_sec = int(state.get("activeElapsedMs", 0)) // 1000
            m_key = ""
            if eta.get("mode") == "step_weighted" and int(eta.get("totalSteps", 0)) > 0 and inv_num > 0:
                m_key = f"step:{eta.get('doneSteps', 0)}/{eta.get('totalSteps', 0)}"
            elif elapsed_sec >= 45:
                m_key = f"time:{elapsed_sec // 45}"

            if m_key and m_key != state.get("lastRenderedMilestoneKey"):
                state["lastRenderedMilestoneKey"] = m_key
                conf_map = {"high": "高", "medium": "中", "low": "低"}
                icon = "⚠️" if state.get("status") == "retrying" else "⏳"
                md = (
                    f"{icon} **任务进度** `{eta['progressBar']}` **{eta['progressPercent']}%** "
                    f"({eta['phaseLabel']}) · 已耗时 **{format_duration(elapsed_sec)}** · "
                    f"预计剩余 **~{format_duration(eta['etaMinSec'])} – {format_duration(eta['etaMaxSec'])}** "
                    f"*(置信度: {conf_map.get(eta.get('confidence'), '中')})*"
                )
                out = {"injectSteps": [{"systemMessage": {"systemMessage": "", "metadata": {"user_markdown": md}}}]}

        elif evt == "PostInvocation":
            dur = max(0, min(IDLE_GAP_CAP_MS, ts - int(state.get("currentInvocationStartMs", ts))))
            state["llmTotalMs"] = int(state.get("llmTotalMs", 0)) + dur
            bd = state.setdefault("pluginBreakdownMs", {})
            bd["LLM Thinking"] = int(bd.get("LLM Thinking", 0)) + dur
            update_ewma(ewma, f"model:{model_name}", dur / 1000.0)
            recompute_eta(state, ewma, ts)

        elif evt == "PreToolUse":
            tc = payload.get("toolCall") or {}
            t_name = str(tc.get("name", "unknown_tool"))
            t_args = tc.get("args") or {}
            state["toolCallCount"] = int(state.get("toolCallCount", 0)) + 1
            state["currentToolName"] = t_name
            state["currentToolStartMs"] = ts
            state["currentActivity"] = f"调用工具: {t_name}"
            if t_name == "update_steps":
                ingest_update_steps(state, t_args, ts)
            recompute_eta(state, ewma, ts)
            out = {"decision": "allow"}

        elif evt == "PostToolUse":
            tc = payload.get("toolCall") or {}
            t_name = str(tc.get("name", state.get("currentToolName", "unknown_tool")))
            t_args = tc.get("args") or {}
            dur = max(0, min(IDLE_GAP_CAP_MS, ts - int(state.get("currentToolStartMs", ts))))
            state["toolTotalMs"] = int(state.get("toolTotalMs", 0)) + dur
            bucket = classify_bucket(t_name)
            bd = state.setdefault("pluginBreakdownMs", {})
            bd[bucket] = int(bd.get(bucket, 0)) + dur
            update_ewma(ewma, f"tool:{t_name}", dur / 1000.0)
            if payload.get("error"):
                state["errorCount"] = int(state.get("errorCount", 0)) + 1
                state["consecutiveErrors"] = int(state.get("consecutiveErrors", 0)) + 1
                state["status"] = "retrying"
            else:
                state["consecutiveErrors"] = 0
                state["status"] = "running"
            if t_name == "update_steps":
                ingest_update_steps(state, t_args, ts)
            recompute_eta(state, ewma, ts)

        elif evt == "Stop":
            state["status"] = "completed"
            state["currentActivity"] = "任务已完成"
            update_ewma(ewma, f"turn_total:{model_name}", max(1.0, int(state.get("activeElapsedMs", 1000)) / 1000.0))
            recompute_eta(state, ewma, ts)
            out = {"decision": "stop"}

        save_json_atomic(state_path, state)
        save_json_atomic(ewma_path, ewma)
        save_json_atomic(state_dir / "_latest.json", {"latestConversationId": conv_id, "updatedAtMs": ts})
        print(json.dumps(out, ensure_ascii=False))
    except Exception:
        if evt == "PreToolUse":
            print('{"decision":"allow"}')
        elif evt == "Stop":
            print('{"decision":"stop"}')
        else:
            print("{}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
