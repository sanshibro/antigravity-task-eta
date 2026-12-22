#!/usr/bin/env python3
"""
Task ETA 2.0 Cross-Platform Single-Source-of-Truth stdio MCP Server + MCP App Host.
Shares evaluate_survival_eta from collector.py so Collector, Server, and UI are 100% consistent!
"""

from __future__ import annotations

import json
import os
import sys
import time
from pathlib import Path

# Import unified V2 survival & file-locking primitives from collector.py
COLLECTOR_DIR = Path(__file__).resolve().parents[1] / "collector"
if str(COLLECTOR_DIR) not in sys.path:
    sys.path.insert(0, str(COLLECTOR_DIR))

from collector import (  # noqa: E402
    ENGINE_VERSION,
    bootstrap_corpus,
    ensure_frozen_checkpoints,
    evaluate_survival_eta,
    extract_user_request_only,
    file_lock,
    has_explicit_steps,
    inspect_transcript_tail,
    read_json_safe,
    write_json_atomic,
    write_json_atomic_unlocked,
)

APP_URI = "ui://task-eta/app.html"
_LAST_SEQ = 0


def next_server_seq() -> int:
    global _LAST_SEQ
    now = int(time.time() * 1000)
    _LAST_SEQ = (now if now > _LAST_SEQ else _LAST_SEQ + 1)
    return _LAST_SEQ


def parse_cli_args(argv: list[str]) -> tuple[Path, Path]:
    env_root = os.environ.get("PLUGIN_ROOT", "").strip()
    plugin_root = Path(env_root) if (env_root and "${" not in env_root) else Path(__file__).resolve().parents[2]
    env_data = os.environ.get("PLUGIN_DATA", "").strip()
    data_dir_str = env_data if "${" not in env_data else ""
    i = 0
    while i < len(argv):
        if argv[i] == "--plugin-root" and i + 1 < len(argv):
            val = argv[i + 1]
            if val and "${" not in val:
                plugin_root = Path(val)
            i += 2
        elif argv[i] == "--data-dir" and i + 1 < len(argv):
            val = argv[i + 1]
            if val and "${" not in val:
                data_dir_str = val
            i += 2
        else:
            i += 1
    default_agy_data = Path.home() / ".gemini" / "antigravity" / "plugin_data" / "task-eta"
    if data_dir_str:
        data_dir = Path(data_dir_str)
    elif default_agy_data.exists():
        data_dir = default_agy_data
    else:
        data_dir = Path.home() / ".cache" / "antigravity-task-eta"
    return plugin_root, data_dir


def resolve_conv_id(data_dir: Path, requested: str) -> str:
    if requested:
        return requested
    d = read_json_safe(data_dir / "state" / "_latest.json")
    return str(d.get("latestConversationId") or "default")


def is_active_status(status: str) -> bool:
    return status in ("running", "retrying", "background_running", "waiting_user")


def detect_external_cancel_safe(state: dict, cid: str, state_path: Path) -> None:
    status = str(state.get("status", ""))
    if status not in ("running", "retrying"):
        return
    tel = inspect_transcript_tail({"transcriptPath": state.get("transcriptPath", "")}, cid)
    if not tel or not tel.get("lastStepIsCanceled"):
        return
    m_step = int(state.get("missionStartUserStepIndex", -1))
    if m_step >= 0 and int(tel.get("lastStepIndex", -1)) < m_step:
        return
    if int(tel.get("latestUserStepIndex", -1)) > int(tel.get("lastStepIndex", -1)):
        return
    now = int(time.time() * 1000)
    with file_lock(state_path):
        fresh = read_json_safe(state_path)
        if not fresh or fresh.get("status") not in ("running", "retrying"):
            return
        if fresh.get("missionGeneration", 1) != state.get("missionGeneration", 1):
            return
        in_flight = max(0, min(3_600_000, now - int(fresh.get("updatedAtMs", now) or now)))
        fresh["activeElapsedMs"] = int(fresh.get("activeElapsedMs", 0) or 0) + in_flight
        fresh["updatedAtMs"] = now
        fresh["status"] = "canceled"
        fresh["backgroundActive"] = False
        fresh["frozenProgressPercent"] = int((fresh.get("eta") or {}).get("progressPercent", 10) or 10)
        fresh["currentActivity"] = "已停止 (检测到用户手动取消)"
        write_json_atomic_unlocked(state_path, fresh)
        state.update(fresh)


def compute_unified_live_eta(state: dict, corpus: list[dict], state_path: Path | None = None) -> dict:
    now = int(time.time() * 1000)
    status = str(state.get("status", "completed"))
    updated_at = int(state.get("updatedAtMs", now) or now)
    in_flight = min(14_400_000, max(0, now - updated_at)) if updated_at > 0 else 0
    live_active = int(state.get("activeElapsedMs", 0) or 0)

    if status in ("running", "retrying", "background_running"):
        live_active += in_flight
        state["activeElapsedMs"] = live_active
    elif status == "waiting_user":
        state["userWaitElapsedMs"] = int(state.get("userWaitElapsedMs", 0) or 0) + in_flight

    elap_sec = max(0, round(live_active / 1000.0))
    is_done = status == "completed"
    if state_path and state_path.exists():
        ensure_frozen_checkpoints(state, corpus, elap_sec, is_done, now)

    eta = evaluate_survival_eta(state, corpus, elap_sec)
    init_pt = int(state.get("initialTotalPointSec", 0) or eta["totalPointSec"])
    eta["initialTotalPointSec"] = init_pt
    eta["initialTotalMinSec"] = int(state.get("initialTotalMinSec", 0) or eta["totalMinSec"])
    eta["initialTotalMaxSec"] = int(state.get("initialTotalMaxSec", 0) or eta["totalMaxSec"])
    eta["explicitTargetSec"] = int(state.get("explicitTargetSec", 0) or 0)
    if has_explicit_steps(state):
        steps = state.get("steps") or []
        done_cnt = sum(1 for s in steps if isinstance(s, dict) and s.get("status") in ("done", "skipped"))
        eta["doneSteps"] = done_cnt
        eta["totalSteps"] = len(steps)
        eta["stepProgressPercent"] = round((done_cnt * 100.0) / max(1, len(steps)))
        eta["phaseLabel"] = "整场任务已完成" if is_done else f"步骤 {min(len(steps), done_cnt + 1)}/{len(steps)}"
    else:
        eta["phaseLabel"] = "整场任务已完成" if is_done else str(state.get("currentActivity", "执行中"))
    state["eta"] = eta
    return state


def build_task_title(st: dict, cid: str) -> str:
    prompt = " ".join(extract_user_request_only(str(st.get("lastUserInput", ""))).split())
    if prompt:
        return (prompt[:24] + "…") if len(prompt) > 24 else prompt
    return f"会话 #{cid[:6]}"


def load_corpus_list(data_dir: Path) -> list[dict]:
    doc = read_json_safe(data_dir / "history" / "survival_corpus.json")
    m = doc.get("missions")
    return m if isinstance(m, list) and m else bootstrap_corpus()


def build_concurrent_overview(data_dir: Path, corpus: list[dict]) -> tuple[list[dict], int]:
    state_dir = data_dir / "state"
    if not state_dir.exists():
        return [], 0
    now = int(time.time() * 1000)
    files = sorted(
        [f for f in state_dir.glob("*.json") if f.name != "_latest.json" and not f.name.endswith((".tmp", ".lock"))],
        key=lambda p: p.stat().st_mtime,
        reverse=True,
    )[:12]
    active_items, done_items = [], []
    for f in files:
        st = read_json_safe(f)
        if not st:
            continue
        cid = str(st.get("conversationId") or f.stem)
        detect_external_cancel_safe(st, cid, f)
        status = str(st.get("status", "completed"))
        updated_at = int(st.get("updatedAtMs", 0) or 0)
        is_act = is_active_status(status) and (0 <= (now - updated_at) <= 14_400_000)
        if is_act:
            st = compute_unified_live_eta(st, corpus, None)
        eta = st.get("eta") or {}
        elap = int(eta.get("elapsedSec", round(int(st.get("activeElapsedMs", 0) or 0) / 1000.0)))
        rem_pt = int(eta.get("etaPointSec", 0) or 0)
        item = {
            "conversationId": cid,
            "shortId": cid[:6],
            "title": build_task_title(st, cid),
            "status": status,
            "isActive": is_act,
            "progressPercent": int(eta.get("progressPercent", 100 if status == "completed" else 0)),
            "elapsedSec": elap,
            "etaPointSec": rem_pt,
            "etaMinSec": int(eta.get("etaMinSec", 0) or 0),
            "etaMaxSec": int(eta.get("etaMaxSec", 0) or 0),
            "totalPointSec": int(eta.get("totalPointSec", elap + rem_pt)),
            "scopeExpanded": bool(eta.get("scopeExpanded", False)),
            "phaseLabel": str(eta.get("phaseLabel", "")),
            "modelName": str(st.get("modelName", "auto")),
            "updatedAtMs": updated_at,
        }
        if is_act:
            active_items.append(item)
        elif len(done_items) < 4 and (0 <= (now - updated_at) <= 86_400_000):
            done_items.append(item)
    return (active_items + done_items)[:8], len(active_items)


def load_state(data_dir: Path, requested: str, concurrent: list[dict], corpus: list[dict]) -> dict:
    cid = resolve_conv_id(data_dir, requested)
    if not requested and concurrent:
        latest_active = any(t.get("conversationId") == cid and t.get("isActive") for t in concurrent)
        first_active = next((str(t.get("conversationId")) for t in concurrent if t.get("isActive")), "")
        if not latest_active and first_active:
            cid = first_active
    p = data_dir / "state" / f"{cid}.json"
    st = read_json_safe(p)
    if st:
        detect_external_cancel_safe(st, cid, p)
        return compute_unified_live_eta(st, corpus, p)
    return {
        "conversationId": cid,
        "status": "completed",
        "activeElapsedMs": 0,
        "modelName": "auto",
        "currentActivity": "等待新任务开始",
        "eta": {"progressPercent": 0, "etaPointSec": 0, "etaMinSec": 0, "etaMaxSec": 0, "confidence": "medium", "phaseLabel": "空闲"},
        "steps": [],
        "pluginBreakdownMs": {},
    }


def handle_request(method: str, params: dict, plugin_root: Path, data_dir: Path) -> dict:
    if method == "initialize":
        return {
            "protocolVersion": "2025-03-26",
            "capabilities": {"tools": {}, "resources": {}},
            "serverInfo": {"name": "antigravity-task-eta", "version": ENGINE_VERSION},
        }
    if method in ("ping", "logging/setLevel"):
        return {}
    if method == "resources/list":
        return {
            "resources": [{
                "uri": APP_URI,
                "name": "Task ETA 2.0 Progress Bar Dashboard",
                "mimeType": "text/html;profile=mcp-app",
                "_meta": {"ui": {"prefersBorder": False}, "com.google.antigravity/ui": {"scrollable": False}},
            }]
        }
    if method == "resources/read":
        html_path = plugin_root / "src" / "ui" / "app.html"
        html = html_path.read_text(encoding="utf-8") if html_path.exists() else "<html><body>UI missing</body></html>"
        return {"contents": [{"uri": APP_URI, "mimeType": "text/html;profile=mcp-app", "text": html}]}
    if method == "tools/list":
        return {
            "tools": [
                {
                    "name": "open_task_eta",
                    "title": "Task ETA Progress Bar",
                    "description": "Opens the Task ETA 2.0 Progress Bar widget.",
                    "inputSchema": {"type": "object", "properties": {"conversationId": {"type": "string"}}},
                    "_meta": {
                        "ui": {"resourceUri": APP_URI, "visibility": ["model", "app"]},
                        "com.google.antigravity/ui": {"entrypoints": [{"type": "aux_pane", "title": "Task ETA"}, {"type": "global", "title": "Task ETA"}]},
                    },
                },
                {
                    "name": "eta_get_live_state",
                    "title": "Get Live Task ETA State",
                    "description": "Returns unified server-computed live task progress and conditional survival ETA.",
                    "inputSchema": {"type": "object", "properties": {"conversationId": {"type": "string"}, "clientUiVersion": {"type": "string"}}},
                    "_meta": {"ui": {"visibility": ["model", "app"]}},
                },
                {
                    "name": "eta_report_progress",
                    "title": "Report External Sub-Step Progress",
                    "description": "External sub-step progress endpoint.",
                    "inputSchema": {
                        "type": "object",
                        "properties": {"conversationId": {"type": "string"}, "percent": {"type": "integer"}, "label": {"type": "string"}},
                        "required": ["percent", "label"],
                    },
                },
            ]
        }
    if method == "tools/call":
        name = str((params or {}).get("name", ""))
        args = (params or {}).get("arguments") or {}
        if name in ("open_task_eta", "eta_get_live_state"):
            corpus = load_corpus_list(data_dir)
            concurrent, active_cnt = build_concurrent_overview(data_dir, corpus)
            st = load_state(data_dir, str(args.get("conversationId", "")), concurrent, corpus)
            st["_serverSeq"] = next_server_seq()
            st["_engineVersion"] = ENGINE_VERSION
            st["_concurrentTasks"] = concurrent
            st["_activeTaskCount"] = active_cnt
            real_cnt = sum(1 for r in corpus if not r.get("isBootstrap") and not r.get("ambiguousIdle"))
            st["_mlSummary"] = {"enabled": True, "engineVersion": ENGINE_VERSION, "algorithm": "Empirical Conditional Survival Quantiles (P10–P50–P90)", "corpusSampleCount": real_cnt, "promptSampleCount": real_cnt}
            st["_accuracyLedger"] = {"totalV2Missions": 0, "learnedBuckets": 0, "recent": []}
            html_path = plugin_root / "src" / "ui" / "app.html"
            if html_path.exists():
                disk_ver = str(html_path.stat().st_mtime_ns)
                st["_uiVersion"] = disk_ver
                client_ver = str(args.get("clientUiVersion", ""))
                if client_ver and client_ver != disk_ver:
                    st["_hotReloadHtml"] = html_path.read_text(encoding="utf-8")
            eta = st.get("eta", {})
            summary = f"Task ETA 2.0: [{eta.get('progressBar', '')}] {eta.get('progressPercent', 0)}% | Remaining P50: ~{eta.get('etaPointSec', 0)}s"
            return {"content": [{"type": "text", "text": summary}], "structuredContent": st}
        if name == "eta_report_progress":
            cid = resolve_conv_id(data_dir, str(args.get("conversationId", "")))
            pct = max(0, min(100, int(args.get("percent", 50))))
            label = str(args.get("label", "External progress"))
            write_json_atomic(data_dir / "external_progress" / f"{cid}.json", {"percent": pct, "label": label, "updatedAtMs": int(time.time() * 1000)})
            return {"content": [{"type": "text", "text": f"Updated external sub-step progress to {pct}% ({label})."}]}
    raise KeyError(f"Method not found: {method}")


def main() -> int:
    plugin_root, data_dir = parse_cli_args(sys.argv[1:])
    while True:
        raw_line = sys.stdin.buffer.readline()
        if not raw_line:
            break
        line = raw_line.decode("utf-8-sig", errors="replace").strip().strip("\ufeff")
        if not line:
            continue
        try:
            req = json.loads(line)
        except Exception:
            continue
        if "id" not in req:
            continue
        req_id = req["id"]
        try:
            res = handle_request(str(req.get("method", "")), req.get("params") or {}, plugin_root, data_dir)
            out = {"jsonrpc": "2.0", "id": req_id, "result": res}
        except Exception as exc:
            out = {"jsonrpc": "2.0", "id": req_id, "error": {"code": -32601, "message": str(exc)}}
        sys.stdout.buffer.write((json.dumps(out, ensure_ascii=False) + "\n").encode("utf-8"))
        sys.stdout.buffer.flush()
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
