---
name: task-eta
description: Inspect live task progress bars, dynamic remaining-time (ETA) intervals, historical tool/plugin latency breakdowns, and external sub-step progress integration. Activate when the user asks how much longer a task will take, opens the ETA progress bar dashboard, or wants to calibrate workspace timing priors.
---

# Task ETA 2.0 & Progress Bar Skill

Use this skill ONLY when the user explicitly asks to:
1. View or open the interactive **Task ETA Progress Bar** widget (`open_task_eta`).
2. Check current remaining-time estimates (`P50` countdown and `P10–P90` interval), Option A time-ratio progress, or immutable checkpoint snapshots (`eta_get_live_state`).
3. Report fine-grained sub-step percentages (`0%`–`100%`) from deterministic external batch scripts or partner plugins (`eta_report_progress`).

## Zero-Intrusion & Side-Pane Coexistence

- **100% Passive by Default**: `task-eta` observes lifecycle events passively via `hooks.json` with zero prompt or chat markdown injection. Never call `eta_report_progress`, `update_steps`, or `update_focus` solely to assist ETA estimation.
- **Side-Pane Coexistence**: Only call `open_task_eta` when the user asks for the visual dashboard or clicks its entrypoint, avoiding interference with other side-pane apps (`CAD Viewport`, browser preview, etc.).
- **External Progress Bridge**: Deterministic external build scripts or partner plugins can also write `{"percent": 45, "label": "Compiling module 9/20", "updatedAtMs": ...}` to `${PLUGIN_DATA}/external_progress/<conversationId>.json`.
