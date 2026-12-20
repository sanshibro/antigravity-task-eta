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
        tau_rem = max(1.0, old_pt * 0.075)
        soft_rem = 0.5 * (diff_rem + (diff_rem * diff_rem + 4.0 * tau_rem * tau_rem) ** 0.5)
        tail_rem = (delta_s - old_pt) * 0.18 if delta_s > old_pt else 0.0
        live_rem = max(1, round(soft_rem + tail_rem))
        half_span = max(1, (old_max - old_min) // 2)
        rem_min = max(1, live_rem - half_span)
        rem_max = max(rem_min + 2, live_rem + half_span)
        tot_pt = live_elap + live_rem
        prev_pct = int(eta.get("progressPercent", 2) or 2)
        live_pct = max(2, min(96, round((live_elap / max(1, tot_pt)) * 100)))
        if live_pct < prev_pct and prev_pct < 96:
            live_pct = prev_pct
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


def load_state(data_dir: Path, requested: str) -> dict:
    cid = resolve_conv_id(data_dir, requested)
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
            "serverInfo": {"name": "antigravity-task-eta", "version": "0.2.5"},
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
                    "description": "Returns live task progress bar metrics, remaining time estimate, and plugin/tool latency breakdown.",
                    "inputSchema": {"type": "object", "properties": {"conversationId": {"type": "string"}}},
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
            st = load_state(data_dir, str(args.get("conversationId", "")))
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
