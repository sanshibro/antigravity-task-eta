---
name: task-eta
description: Inspect live task progress bars, dynamic remaining-time (ETA) intervals, historical tool/plugin latency breakdowns, and external sub-step progress integration. Activate when the user asks how much longer a task will take, opens the ETA progress bar dashboard, or wants to calibrate workspace timing priors.
---

# Task ETA & Progress Bar Skill

Use this skill when the user asks to:
1. View or open the interactive **Task ETA Progress Bar** widget (`open_task_eta`).
2. Check current remaining-time estimates, confidence levels, and per-step or per-plugin time breakdowns (`eta_get_live_state`).
3. Report fine-grained sub-step percentages (`0%`–`100%`) from long-running batch workflows or external scripts (`eta_report_progress`).

## Seamless Multi-Plugin Integration

- **Side Pane Coexistence**: Only call `open_task_eta` when the user asks for the visual dashboard or clicks its entrypoint. During automated CAD, browser, or preview tasks where another plugin actively uses the side pane (`aux_pane`), rely on the automatic zero-token inline milestone progress bar rendered by `hooks.json`.
- **External Progress Bridge**: External build scripts or partner plugins can also write `{"percent": 45, "label": "Compiling module 9/20", "updatedAtUnixMs": ...}` to `${PLUGIN_DATA}/external_progress/<conversationId>.json` for zero-RPC progress bar updates.
