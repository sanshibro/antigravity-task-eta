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


def load_state(data_dir: Path, requested: str) -> dict:
    cid = resolve_conv_id(data_dir, requested)
    p = data_dir / "state" / f"{cid}.json"
    if p.exists():
        try:
            return json.loads(p.read_text(encoding="utf-8"))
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
            "serverInfo": {"name": "antigravity-task-eta", "version": "0.1.0"},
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
