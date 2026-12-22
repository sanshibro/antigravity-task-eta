# Task ETA Passive Observation & Non-Intrusion Rules

- Task ETA observes execution passively through lifecycle hooks. Never call `update_steps`, `update_focus`, or any other tool solely for ETA estimation, and never invent steps or tags for the progress bar.
- Do not call Task ETA MCP tools (`open_task_eta`, `eta_get_live_state`, `eta_report_progress`) during normal task execution unless the user explicitly asks about remaining time, task progress, or opening the Task ETA panel.
- Never alter or override domain-specific safety rules or side-pane workflows from other installed plugins (such as CAD Viewport, Browser Preview, or cloud deployment guards).
