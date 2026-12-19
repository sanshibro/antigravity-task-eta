# Task ETA & Progress Bar Anchoring Guidelines

- For multi-step tasks (3 or more distinct phases), keep `update_steps` up to date with concise, uniform-granularity step titles so the Task ETA progress bar can compute accurate remaining-time intervals.
- Do not call ETA inspection tools during normal execution unless the user explicitly asks about remaining time, task progress, or historical duration statistics.
- Never alter or override domain-specific safety rules or side-pane workflows from other installed plugins (such as CAD Viewport, Browser Preview, or cloud deployment guards).
