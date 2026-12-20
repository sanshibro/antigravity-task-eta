<p align="center">
  <img src="assets/logo.svg" width="96" height="96" alt="Task ETA Logo" />
</p>

<h1 align="center">antigravity-task-eta</h1>

<p align="center">
  <strong>Real-Time Task Progress Bars, Multi-Task Monitor &amp; Online Supervised Learning ETA Estimator for Google Antigravity</strong><br/>
  3-Stage Log-Bayesian Huber-Ridge (RLS) + Conformal Intervals · 1Hz Softplus Curve · Parallel Session Switcher · Zero-Token Milestones
</p>

<p align="center">
  <a href="./README.md"><strong>🇨🇳 简体中文</strong></a> ·
  <a href="./README.en.md"><strong>🇺🇸 English</strong></a> ·
  <a href="./reports/SUPERVISED_ML_REPORT.md"><strong>🧠 Supervised ML 5-Fold CV Report (v0.4.0)</strong></a> ·
  <a href="./reports/REALTIME_TEST_REPORT.md"><strong>📊 1Hz Wall-Clock Benchmark</strong></a>
</p>

---

## ✨ Key Highlights (`v0.4.0`)

0. **Zero-Dependency Online Supervised Learning Engine (Log-Bayesian Huber-Ridge + RLS + Split Conformal)**
   - Ships three lightweight linear-in-log-space regressors compiled directly into native C# (`<0.15ms` inference & Sherman-Morrison incremental updates, mirrored in pure stdlib Python):
     - **Model A (`t=0s` Prompt & Context Regressor, 14 features)**: Combines workspace EWMA anchors with conversation context depth, per-session duration momentum, multimodal attachment flags, model tier, confirmation triggers, and domain intent.
     - **Model B (`update_steps` Composition Regressor, 14 features)**: Calibrates multi-step plans across research, doc/content, coding, verification, and deployment fractions.
     - **Model C (Mid-Execution Dynamic Remaining-Time Regressor, 10 features)**: Incorporates tool-call density, heavy-tail elapsed hazard ratio, and *edited-unverified vs. verified-wrapup* states, reducing mid-mission median remaining-time error by **30.3%** (`110.1s -> 76.7s`) across 1,757 real checkpoints in Group-5-Fold CV.
   - Includes `scripts/train-supervised-model.ps1` to pre-train locally on existing historical session transcripts in `<1s`, plus live feature attribution chips in the side-pane UI.

1. **Multi-Task Concurrent Monitor & Zero-Flicker Focus**
   - Automatically detects all concurrently running Antigravity conversations and subagent tasks, rendering live **1Hz mini progress bars, elapsed times, and remaining ETAs** side by side at the top of the panel.
   - Uses sticky active focus (`stickyActiveConvId`) + one-click session pinning to prevent panel flickering when parallel sessions interleave tool hooks, and automatically transitions focus to remaining active tasks as soon as a sibling task finishes.

2. **4-Tier MCP App Side-Pane Dashboard + Zero-Token Inline Progress Bar**
   - **Tier 1 — Concurrent Tasks Monitor**: Live parallel session overview and instant switcher.
   - **Tier 2 — Whole-Mission Overview**: Shimmering progress bar + tight `±5%–9%` dynamic total duration estimate vs. locked initial baseline, active/background elapsed split, and remaining ETA.
   - **Tier 3 — Stage & Sub-Phase Breakdown**: Per-step timing split across `LLM Thinking`, `Core Tools`, `Shell & Commands`, and `MCP Plugins`.
   - **Tier 4 — Cross-Plugin Telemetry & Collapsible Accuracy Ledger**: Stacked plugin latency bar plus a self-learning ledger comparing initial baseline predictions against actual completion times using symmetric ratio accuracy $\frac{\min(\hat{T}, T)}{\max(\hat{T}, T)} \times 100\%$.
   - **Zero-Token Chat Milestones**: Injects concise milestone bars via `PreInvocation` `metadata.user_markdown` (`systemMessage: ""`, **0 LLM context tokens**).

3. **1Hz Softplus Estimator, 3-Archetype Separation & Dual-Path Cancel Freeze**
   - Separates `qa_plan` (2 stages), `inspect_audit` (3 stages), and `code_build` / `update_steps` (4+ stages) into independent Winsorized EWMA buckets.
   - Continuous Softplus remaining-time curve achieves **`1.88%` RMSE** on 16s pure planning turns and **`4.04%` RMSE** on 26s multi-step build + compile-error retry turns, with **zero backward progress drops**.
   - Immediately freezes timers (`0s` post-cancel drift) on both `Stop` hook `USER_CANCELED` (immune to idle subagent `fullyIdle=false`) and mid-stream LLM aborts (`transcript.jsonl` `"status":"CANCELED"` detection).

---

## 🚀 Installation & Verification

### Install via Antigravity CLI
```bash
agy plugin install https://github.com/sanshibro/antigravity-task-eta
```

### Zero-Dependency Native Build & Global Install on Windows
Uses built-in Windows `.NET Framework csc.exe` (no Python or Node.js required) to compile native binaries (`bin\eta-collector.exe`, `bin\eta-mcp-server.exe`) and install into `%USERPROFILE%\.gemini\config\plugins\task-eta`:

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\install-global.ps1
```

### macOS & Linux
Automatically runs zero-dependency Python 3 implementations (`src/collector/collector.py` and `src/server/eta_mcp_server.py`) via `eta-collector` and `eta-mcp-server` wrappers.

### Run Verification Suites
```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\test-smoke.ps1
powershell -ExecutionPolicy Bypass -File .\scripts\test-multitask-and-ledger.ps1
powershell -ExecutionPolicy Bypass -File .\scripts\realtime-curve-benchmark.ps1
```

---

## 📄 License

Released under the [MIT License](LICENSE).
