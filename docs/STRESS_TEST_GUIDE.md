# 1 小时低 Token 消耗压测与实测对话方案

为了在**不浪费大量 LLM Token** 的前提下，真实检验 `antigravity-task-eta` 在长周期（~60 分钟）多插件任务中的稳定性、总耗时估算精度与单步阶段耗时分析能力，我们采用**“零 Token 后台长稳压测 + 少量关键节点真实对话验证”**的双轨测试方案。

---

## 一、零 Token 后台 60 分钟长稳压测（核心主力）

直接运行 `scripts/stress-test.ps1 -DurationMinutes 60`，持续 1 小时向原生 `eta-collector.exe` 与 `eta-mcp-server.exe` 注入模拟的完整 Antigravity 生命周期事件（含 `update_steps`、GemCAD FEA、Netlify 部署、Supabase 迁移、终端报错重试、多会话并发切换）：

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\stress-test.ps1 -DurationMinutes 60
```

- **Token 消耗**：**0 Token**（纯本地进程压测，每隔 15 秒刷新 `reports/stress-test-latest.md`）
- **核心观测指标**：
  - Hook P50 / P95 / P99 响应延迟（目标 P95 `< 80ms`）
  - JSON 契约零损坏率（`JSON Contract Errors = 0`）
  - 预计总耗时（`totalMinSec ~ totalMaxSec`）与单步阶段归因（`LLM / 文件 / 命令 / 插件 / 重试`）准确率
- **定时巡检节奏**：通过 Antigravity `schedule` 每 20 分钟唤醒一次 Agent（1 小时仅唤醒 3 次，极省 Token），读取报告 → 如有异常自动修复并 `git push` → 满 1 小时输出最终压测复盘。

---

## 二、1 小时低 Token 真实对话测试脚本（按阶段体验）

如果你想亲自在聊天框里用真实任务检验插件的总耗时与每步阶段分析，推荐以下 **4 轮低 Token 渐进式测试对话**（每轮间隔 10–15 分钟，避免无意义长上下文堆积）：

1. **第 1 轮（0–15 min · 冷启动 + 多步基准）**
   > `打开 Task ETA 面板，然后分 4 步给本项目增加一个查看本机 EWMA 历史耗时的导出脚本并运行测试。`
   - **验证点**：观察右侧 **Task ETA** 面板实时显示「预计总耗时」「每一步当前所处子阶段（LLM / 文件 / 命令）」。
2. **第 2 轮（15–30 min · 报错重试修正测试）**
   > `故意写一个会失败的边界单元测试，跑完报错后再修复并重新通过，观察进度条重试惩罚。`
   - **验证点**：观察报错时进度条切换为琥珀色警示态，单步卡片标注 `⚠ 重试 1次`，总耗时上限自动上调。
3. **第 3 轮（30–45 min · 跨插件协同与外部子进度）**
   > `运行一次 60 秒的本地压测并在每 25% 通过 eta_report_progress 回传子进度。`
   - **验证点**：验证第三方脚本/插件推送精确子进度后，主进度条平滑跟进且置信度提升。
4. **第 4 轮（45–60 min · EWMA 自校准对比复盘）**
   > `读取我的 1 小时压测报告 reports/stress-test-latest.md，对比冷启动与 1 小时后的延迟和估算偏差并推送报告到 GitHub。`
