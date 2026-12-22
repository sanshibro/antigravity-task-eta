<p align="center">
  <img src="assets/logo.svg" width="96" height="96" alt="Task ETA Logo" />
</p>

<h1 align="center">antigravity-task-eta</h1>

<p align="center">
  <strong>Google Antigravity 零打扰实时任务进度条、多任务并发监控与条件生存分位数（ETA）估算插件</strong><br/>
  V2.0 条件生存分位数 (P50 倒计时 + P10–P90 区间) · 方案 A 诚实时间占比 · 不可覆盖检查点快照 · 100% 零打扰被动观测
</p>

<p align="center">
  <a href="./README.md"><strong>🇨🇳 简体中文</strong></a> ·
  <a href="./README.en.md"><strong>🇺🇸 English</strong></a> ·
  <a href="./reports/TASK_ETA_V2_EVALUATION_REPORT.md"><strong>📊 V2.0 时序留出集与 P0 隔离评测报告</strong></a> ·
  <a href="./docs/TASK_ETA_V2_IMPLEMENTATION_PLAN.md"><strong>📐 V2.0 架构设计文档</strong></a>
</p>

<p align="center">
  <img src="https://img.shields.io/badge/version-2.0.0-38bdf8?style=flat-square" alt="Version 2.0.0" />
  <img src="https://img.shields.io/badge/platform-Windows%20%7C%20macOS%20%7C%20Linux-34d399?style=flat-square" alt="Platform" />
  <img src="https://img.shields.io/badge/agent%20intrusion-0%20tokens%20%2F%200%20prompts-a78bfa?style=flat-square" alt="Zero Intrusion" />
  <img src="https://img.shields.io/badge/license-MIT-fbbf24?style=flat-square" alt="MIT License" />
</p>

---

## ✨ Task ETA 2.0 核心架构升级

### 1. 100% 零打扰纯被动事实采集（Fact-Only Lifecycle Hooks）
- **零 Prompt / 零消息注入**：默认不向模型注入任何提示词或聊天 Markdown（`PreInvocation` 默认返回 `{}`），不要求 AI 为估时补步骤或调工具，100% 不干扰 Agent 自主推理。
- **精确任务计时单位与代次隔离（`conversationId` + `missionGeneration` + `userStepIndex`）**：
  - 区分 **活跃执行时间（`activeElapsedMs`）**、**后台等待（`backgroundElapsedMs`）**、**人工确认暂停（`userWaitElapsedMs`，如 `ask_question` 期间完全冻结计时器）** 与 **请求到交付总墙钟（`wallClockMs`）**；
  - 彻底消除 `NotificationTimeoutSeconds` 伪目标污染（修复跨场遗留步骤叠加导致的 8.2 小时误报）、区分 **媒体描述时长**（`“分析一段 15 分钟的视频”` → `0s` 目标）与 **显式持续运行时长**（`“持续监控 15 分钟”` → `900s` 目标），支持任务完成后重复发送同句指令重置及取消后立即重启的代次核验。
- **跨进程互斥锁与原子文件替换**：全链路 `Mutex` / `msvcrt` / `fcntl` 保护整个读-改-写临界区，使用 `<pid>.<guid>.tmp` + `File.Replace` / `os.replace` 原子落盘，并以 512 KiB 字节偏移完整行扫描 `transcript.jsonl`（安全解析 `> 35 KB` 超长单行）。

### 2. 服务端唯一条件生存分位数引擎（Empirical Conditional Survival Quantiles）
- **单一事实源计算（Collector 仅记事实 → Server 统一计算 → UI 纯展示）**：
  - 在本机无泄漏历史轨迹样本库 `survival_corpus.json` 中动态筛选 **当前时刻仍在运行的存活集合** $\mathcal{R}(t) = \{i : T_i > t\}$（每场历史任务在同一检查点最多贡献一次）；
  - 按模型档位、首轮意图、当前输入实际引用的附件以及 $t \ge 15\text{s}$ 因果行为证据（已启动/完成业务工具数、报错重试、编辑验证、本轮静默时长、声明步骤进度）加权计算剩余耗时 **`P50` 中位数倒计时** 与 **`P10–P90` 候选区间**，有效样本不足时平滑回退至宽分组，超历史极值时自动降级为低置信度 Pareto 重尾延续估计。
- **并行子代理关键路径聚合**：通过 `rootConversationId` 与 `toolCall.id` 关联活跃子分支，按 $\max(\text{主线剩余}, \max_j \text{分支剩余}_j + 20\text{s})$ 聚合关键路径（自动排除常驻脱离主线的服务）。

### 3. 方案 A 诚实时间占比进度条与范围扩容提示
- **严格时间比例进度条**：运行中严格显示 $\text{round}\left(\frac{\text{elapsed}}{\text{elapsed} + \text{remaining}_{P50}} \times 100\%\right) \in [1\%, 99\%]$，**仅在确认正常交付（`completed`）时到达 `100%`**；等待人工确认、手动取消、异常终止时独立冻结显示。
- **诚实重估标识**：当运行中途发现错误重试或排查范围扩大、总预计耗时显著上调时，前端不伪造卡在 `94%` 的假单调棘轮，而是诚实按最新剩余时长重算百分比，并醒目标注 **`🔄 新增排查范围，已重新估时`**，同时独立并列展示结构化 **`步骤 X/Y`**。
- **不可覆盖检查点快照账本**：在 `0s / 15s / 30s / 45s / 90s` 与 `first_tool` 自动冻结当时的预测快照（提前完成任务单独标记 `completed_early`，无中间 Hook 时基于因果事件严格无未来泄漏回放），支持真实等待决策质量评估。

---

## 🚀 快速安装与验证

### 本地一键编译与全局热更新安装（Windows PowerShell，零外部依赖）
```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\install-global.ps1
```

### 运行 V2.0 自动化验证与时序评测套件
```powershell
# 1. C# 与 Python 双栈 P0 任务边界、超时去污染、并发锁与检查点快照一致性测试 (54 项断言)
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\test-p0-isolation.ps1

# 2. 基础零打扰冒烟测试
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\test-smoke.ps1

# 3. 提取本机无泄漏存活样本库并运行 P1 时序留出集 + 会话隔离等待决策评测
.\bin\eta-collector.exe --eval-v2 --out-report .\scratch_eval.json
```

---

## 📂 目录结构

```text
antigravity-task-eta/
├── plugin.json                              # Antigravity 插件清单 (v2.0.0)
├── hooks.json                               # 6 大生命周期被动事实采集配置
├── mcp_config.json                          # 本地 Stdio MCP Server 与 MCP App 注册
├── rules/AGENTS.md                          # 零打扰被动观测与侧边栏礼让规则
├── skills/task-eta/SKILL.md                 # 用户显式查询 ETA / 打开面板技能说明
├── src/
│   ├── shared/EtaCore.cs                    # 跨进程原子存储、512KiB 日志尾读取、条件生存分位数核心引擎
│   ├── shared/CorpusExtractor.cs            # 无泄漏历史轨迹提取器与时序留出集/会话隔离评测器
│   ├── collector/Collector.cs & collector.py# C# / Python 语义一致的纯事实生命周期采集器
│   ├── server/EtaMcpServer.cs & .py         # 服务端唯一估算聚合器与热重载宿主
│   └── ui/app.html                          # 方案 A 纯展示侧边栏面板 (含过期序号拒绝与重估提示)
├── scripts/
│   ├── build-windows.ps1                    # 原生二进制一键编译脚本
│   ├── install-global.ps1                   # 全局热更新安装脚本
│   ├── test-p0-isolation.ps1                # C# & Python 双栈 P0 隔离与并发压测脚本
│   └── test-smoke.ps1                       # 零打扰冒烟验证脚本
└── reports/
    └── TASK_ETA_V2_EVALUATION_REPORT.md     # V2.0 P0/P1 完整评测报告
```
