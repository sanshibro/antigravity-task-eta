#!/usr/bin/env python3
"""
Cross-platform zero-dependency stdio MCP Server + MCP App host for Antigravity Task ETA.
Serves ui://task-eta/app.html (text/html;profile=mcp-app) and live progress bar tools.
"""

import json
import os
import sys
import time
from pathlib import Path

APP_URI = "ui://task-eta/app.html"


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
    latest = data_dir / "state" / "_latest.json"
    if latest.exists():
        try:
            return str(json.loads(latest.read_text(encoding="utf-8")).get("latestConversationId", "default"))
        except Exception:
            pass
    return "default"


def interpolate_in_flight(state: dict) -> dict:
    status = str(state.get("status", ""))
    if status not in ("running", "retrying", "background_running"):
        return state
    updated_at = int(state.get("updatedAtMs", 0) or 0)
    if updated_at <= 0:
        return state
    now = int(time.time() * 1000)
    in_flight = max(0, now - updated_at)
    if in_flight <= 0 or in_flight > 14_400_000:
        return state

    live_active = int(state.get("activeElapsedMs", 0) or 0) + in_flight
    state["activeElapsedMs"] = live_active
    eta = state.get("eta")
    if isinstance(eta, dict):
        live_elap = round(live_active / 1000.0)
        prev_elap = int(eta.get("elapsedSec", live_elap) or live_elap)
        delta_s = max(0, live_elap - prev_elap)
        old_min = int(eta.get("etaMinSec", 10) or 10)
        old_max = int(eta.get("etaMaxSec", 18) or 18)
        old_pt = int(eta.get("etaPointSec", (old_min + old_max) // 2) or 12)
        diff_rem = float(old_pt - delta_s)
        tau_rem = max(1.5, old_pt * 0.085)
        soft_rem = 0.5 * (diff_rem + (diff_rem * diff_rem + 4.0 * tau_rem * tau_rem) ** 0.5)
        overrun_start = old_pt * 0.68
        tail_rem = (delta_s - overrun_start) * 0.55 if delta_s > overrun_start else 0.0
        raw_rem = soft_rem + tail_rem
        awaiting_deliv = bool(eta.get("awaitingDeliverable")) or (bool(state.get("hasCreationIntent")) and int(state.get("editsCount", 0) or 0) == 0)
        if awaiting_deliv:
            raw_rem = max(raw_rem, (max(18.0, delta_s * 0.42) + 20.0) if delta_s > 25 else 22.0)
        live_rem = max(2, round(raw_rem))
        long_overrun = delta_s > 42
        old_half = max(2, (old_max - old_min) // 2)
        h_low = max(old_half, round(live_rem * 0.22)) if long_overrun else old_half
        h_high = max(old_half + 5, round(live_rem * 0.35)) if long_overrun else old_half
        rem_min = max(1, live_rem - h_low)
        rem_max = max(rem_min + 2, live_rem + h_high)
        tot_pt = live_elap + live_rem
        prev_pct = int(eta.get("progressPercent", 2) or 2)
        live_pct = round((live_elap / max(1, tot_pt)) * 100)
        if awaiting_deliv and live_pct > 56:
            live_pct = min(68, 56 + round(12 * (1.0 - (2.718281828 ** (-(live_pct - 56) / 22.0)))))
        max_cap = 68 if awaiting_deliv else (88 if long_overrun else 96)
        live_pct = max(2, min(max_cap, live_pct))
        if live_pct < prev_pct <= live_pct + 6 and prev_pct < max_cap:
            live_pct = prev_pct
        if long_overrun:
            eta["confidence"] = "low" if delta_s > 48 else "medium"
            eta["confidenceReason"] = "长思考生成中"
        eta["heavyTailApplied"] = True
        filled = max(0, min(16, round((live_pct / 100.0) * 16)))
        eta.update({
            "progressPercent": live_pct,
            "progressBar": ("█" * filled) + ("░" * (16 - filled)),
            "elapsedSec": live_elap,
            "etaPointSec": live_rem,
            "etaMinSec": rem_min,
            "etaMaxSec": rem_max,
            "totalPointSec": tot_pt,
            "totalMinSec": live_elap + rem_min,
            "totalMaxSec": live_elap + rem_max,
        })
    return state


def build_task_title(st: dict, cid: str) -> str:
    short_id = cid[:6] if cid else "task"
    prompt = " ".join(
        str(st.get("lastUserInput", ""))
        .replace("<USER_REQUEST>", "")
        .replace("</USER_REQUEST>", "")
        .split()
    )
    if prompt:
        return (prompt[:24] + "…") if len(prompt) > 24 else prompt
    steps = st.get("steps") or []
    if steps and isinstance(steps[0], dict) and not steps[0].get("isAutoStage", False):
        t0 = str(steps[0].get("title", "")).strip()
        if t0:
            return (t0[:24] + "…") if len(t0) > 24 else t0
    return f"会话 #{short_id}"


def build_concurrent_overview(data_dir: Path) -> tuple[list[dict], int]:
    state_dir = data_dir / "state"
    if not state_dir.exists():
        return [], 0
    now = int(time.time() * 1000)
    files = sorted(
        [f for f in state_dir.glob("*.json") if f.name != "_latest.json" and not f.name.endswith(".tmp")],
        key=lambda p: p.stat().st_mtime,
        reverse=True,
    )[:12]
    active_items, done_items = [], []
    for f in files:
        try:
            st = json.loads(f.read_text(encoding="utf-8"))
            cid = str(st.get("conversationId") or f.stem)
            status = str(st.get("status", "completed"))
            updated_at = int(st.get("updatedAtMs", 0) or 0)
            is_active = status in ("running", "retrying", "background_running") and (0 < (now - updated_at) <= 14_400_000)
            if is_active:
                st = interpolate_in_flight(st)
            eta = st.get("eta") or {}
            elap = int(eta.get("elapsedSec", round(int(st.get("activeElapsedMs", 0) or 0) / 1000.0)))
            rem_pt = int(eta.get("etaPointSec", 0) or 0)
            item = {
                "conversationId": cid,
                "shortId": cid[:6],
                "title": build_task_title(st, cid),
                "status": status,
                "isActive": is_active,
                "progressPercent": int(eta.get("progressPercent", 100 if status == "completed" else 0)),
                "elapsedSec": elap,
                "etaPointSec": rem_pt,
                "etaMinSec": int(eta.get("etaMinSec", 0) or 0),
                "etaMaxSec": int(eta.get("etaMaxSec", 0) or 0),
                "totalPointSec": int(eta.get("totalPointSec", elap + rem_pt) or (elap + rem_pt)),
                "phaseLabel": str(eta.get("phaseLabel", "")),
                "modelName": str(st.get("modelName", "auto")),
                "updatedAtMs": updated_at,
            }
            if is_active:
                active_items.append(item)
            elif len(done_items) < 4 and (0 < (now - updated_at) <= 86_400_000):
                done_items.append(item)
        except Exception:
            continue
    return (active_items + done_items)[:8], len(active_items)


def load_ml_summary(data_dir: Path) -> dict:
    ml_path = data_dir / "history" / "ml_model.json"
    if ml_path.exists():
        try:
            ml = json.loads(ml_path.read_text(encoding="utf-8"))
            p_cnt = int(ml.get("promptSampleCount", 0) or 0)
            return {
                "enabled": p_cnt >= 5,
                "algorithm": str(ml.get("algorithm", "Log-Bayesian Ridge RLS")),
                "promptSampleCount": p_cnt,
                "stepsSampleCount": int(ml.get("stepsSampleCount", 0) or 0),
                "dynamicSampleCount": int(ml.get("dynamicSampleCount", 0) or 0),
                "onlineUpdatesCount": int(ml.get("onlineUpdatesCount", 0) or 0),
                "cvSummary": ml.get("cvSummary"),
            }
        except Exception:
            pass
    return {"enabled": False, "promptSampleCount": 0, "stepsSampleCount": 0, "dynamicSampleCount": 0, "onlineUpdatesCount": 0}


def load_accuracy_ledger(data_dir: Path) -> dict:
    ewma_path = data_dir / "history" / "ewma.json"
    learned = 0
    if ewma_path.exists():
        try:
            learned = len(json.loads(ewma_path.read_text(encoding="utf-8")))
        except Exception:
            pass
    ledger_path = data_dir / "history" / "accuracy_log.jsonl"
    rows = []
    if ledger_path.exists():
        try:
            for line in ledger_path.read_text(encoding="utf-8").splitlines():
                if line.strip():
                    rows.append(json.loads(line))
        except Exception:
            pass
    total = len(rows)
    window = rows[-10:]
    def calc_ratio_acc(row: dict) -> float:
        im = float(row.get("initialMidSec", 0) or 0)
        ac = float(row.get("actualTotalSec", 0) or 0)
        if im > 0 and ac > 0:
            return round((min(im, ac) / max(im, ac)) * 100.0, 1)
        return 85.0

    accs = [calc_ratio_acc(r) for r in window]
    avg_acc = round(sum(accs) / len(accs), 1) if accs else 0.0
    recent = []
    for r in reversed(rows[-6:]):
        cid = str(r.get("conversationId", ""))
        acc = calc_ratio_acc(r)
        recent.append({
            "timestampMs": r.get("timestampMs", 0),
            "conversationId": cid,
            "shortId": cid[:6],
            "taskTitle": str(r.get("taskTitle") or f"任务 #{cid[:6]}"),
            "baselineSource": str(r.get("baselineSource", "unstructured")),
            "initialMidSec": r.get("initialMidSec", 0),
            "initialTotalMinSec": r.get("initialTotalMinSec", 0),
            "initialTotalMaxSec": r.get("initialTotalMaxSec", 0),
            "actualTotalSec": r.get("actualTotalSec", 0),
            "accuracyPct": acc,
            "withinRange": bool(r.get("withinBaselineRange", False)),
            "modelName": str(r.get("modelName", "auto")),
        })
    return {"totalSamples": total, "learnedBuckets": learned, "avgAccuracyPct": avg_acc, "recent": recent}


def load_state(data_dir: Path, requested: str, concurrent: list[dict]) -> dict:
    cid = resolve_conv_id(data_dir, requested)
    if not requested and concurrent:
        latest_active = any(t.get("conversationId") == cid and t.get("isActive") for t in concurrent)
        first_active = next((str(t.get("conversationId")) for t in concurrent if t.get("isActive")), "")
        if not latest_active and first_active:
            cid = first_active
    p = data_dir / "state" / f"{cid}.json"
    if p.exists():
        try:
            return interpolate_in_flight(json.loads(p.read_text(encoding="utf-8")))
        except Exception:
            pass
    return {
        "conversationId": cid,
        "status": "running",
        "activeElapsedMs": 0,
        "modelName": "auto",
        "currentActivity": "等待新任务开始",
        "eta": {
            "progressPercent": 0,
            "etaMinSec": 0,
            "etaMaxSec": 0,
            "confidence": "medium",
            "phaseLabel": "空闲 / 等待首个步骤",
            "progressBar": "░░░░░░░░░░░░░░░░",
        },
        "steps": [],
        "pluginBreakdownMs": {},
    }


def handle_request(method: str, params: dict, plugin_root: Path, data_dir: Path) -> dict:
    if method == "initialize":
        return {
            "protocolVersion": "2025-03-26",
            "capabilities": {"tools": {}, "resources": {}},
            "serverInfo": {"name": "antigravity-task-eta", "version": "0.4.0"},
        }
    if method == "ping":
        return {}
    if method == "resources/list":
        return {
            "resources": [
                {
                    "uri": APP_URI,
                    "name": "Task ETA & Progress Bar Dashboard",
                    "mimeType": "text/html;profile=mcp-app",
                    "_meta": {
                        "ui": {"prefersBorder": False},
                        "com.google.antigravity/ui": {"scrollable": False},
                    },
                }
            ]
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
                    "description": "Opens the interactive Task ETA & Progress Bar widget showing live completion percentage, remaining time (P50-P80), step waterfall, and cross-plugin latency breakdown.",
                    "inputSchema": {"type": "object", "properties": {"conversationId": {"type": "string"}}},
                    "_meta": {
                        "ui": {"resourceUri": APP_URI, "visibility": ["model", "app"]},
                        "com.google.antigravity/ui": {
                            "entrypoints": [
                                {"type": "aux_pane", "title": "Task ETA"},
                                {"type": "global", "title": "Task ETA"},
                            ]
                        },
                    },
                },
                {
                    "name": "eta_get_live_state",
                    "title": "Get Live Task ETA State",
                    "description": "Returns live task progress bar metrics, remaining time estimate, concurrent running tasks, and plugin/tool latency breakdown.",
                    "inputSchema": {
                        "type": "object",
                        "properties": {
                            "conversationId": {"type": "string"},
                            "clientUiVersion": {"type": "string"},
                        },
                    },
                    "_meta": {"ui": {"visibility": ["model", "app"]}},
                },
                {
                    "name": "eta_report_progress",
                    "title": "Report External Sub-Step Progress",
                    "description": "Open interoperability endpoint allowing external workflows, long-running scripts, or partner plugins to push exact sub-step progress (0-100%) into the Task ETA progress bar.",
                    "inputSchema": {
                        "type": "object",
                        "properties": {
                            "conversationId": {"type": "string"},
                            "percent": {"type": "integer", "minimum": 0, "maximum": 100},
                            "label": {"type": "string"},
                        },
                        "required": ["percent", "label"],
                    },
                },
            ]
        }
    if method == "tools/call":
        name = str((params or {}).get("name", ""))
        args = (params or {}).get("arguments") or {}
        if name in ("open_task_eta", "eta_get_live_state"):
            concurrent, active_cnt = build_concurrent_overview(data_dir)
            st = load_state(data_dir, str(args.get("conversationId", "")), concurrent)
            st["_concurrentTasks"] = concurrent
            st["_activeTaskCount"] = active_cnt
            st["_accuracyLedger"] = load_accuracy_ledger(data_dir)
            st["_mlSummary"] = load_ml_summary(data_dir)
            html_path = plugin_root / "src" / "ui" / "app.html"
            if html_path.exists():
                disk_ver = str(html_path.stat().st_mtime_ns)
                st["_uiVersion"] = disk_ver
                client_ver = str(args.get("clientUiVersion", ""))
                if client_ver and client_ver != disk_ver:
                    st["_hotReloadHtml"] = html_path.read_text(encoding="utf-8")
            eta = st.get("eta", {})
            summary = f"Progress: [{eta.get('progressBar', '')}] {eta.get('progressPercent', 0)}% | ETA: ~{eta.get('etaMinSec', 0)}s - {eta.get('etaMaxSec', 0)}s"
            return {"content": [{"type": "text", "text": summary}], "structuredContent": st}
        if name == "eta_report_progress":
            cid = resolve_conv_id(data_dir, str(args.get("conversationId", "")))
            pct = max(0, min(100, int(args.get("percent", 50))))
            label = str(args.get("label", "External progress"))
            ext_dir = data_dir / "external_progress"
            ext_dir.mkdir(parents=True, exist_ok=True)
            (ext_dir / f"{cid}.json").write_text(
                json.dumps({"percent": pct, "label": label, "updatedAtMs": int(time.time() * 1000)}, ensure_ascii=False),
                encoding="utf-8",
            )
            return {"content": [{"type": "text", "text": f"Updated external sub-step progress to {pct}% ({label})."}]}
    raise KeyError(f"Method not found: {method}")


def main() -> int:
    plugin_root, data_dir = parse_cli_args(sys.argv[1:])
    for line in sys.stdin:
        if not line.strip():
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
        sys.stdout.write(json.dumps(out, ensure_ascii=False) + "\n")
        sys.stdout.flush()
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
