<p align="center">
  <img src="assets/logo.svg" width="96" height="96" alt="Task ETA Logo" />
</p>

<h1 align="center">antigravity-task-eta</h1>

<p align="center">
  <strong>Google Antigravity 实时任务进度条、多任务并发监控与在线监督学习（ETA）估算插件</strong><br/>
  三阶段贝叶斯岭回归 (RLS) + 保形区间 · 1Hz Softplus 平滑曲线 · 多会话并发实时看板 · 零 Token 对话流进度条
</p>

<p align="center">
  <a href="./README.md"><strong>🇨🇳 简体中文</strong></a> ·
  <a href="./README.en.md"><strong>🇺🇸 English</strong></a> ·
  <a href="./reports/SUPERVISED_ML_REPORT.md"><strong>🧠 监督学习 5 折回测报告 (v0.4.0)</strong></a> ·
  <a href="./reports/REALTIME_TEST_REPORT.md"><strong>📊 1Hz 物理墙钟实测报告</strong></a>
</p>

<p align="center">
  <img src="https://img.shields.io/badge/version-0.4.0-38bdf8?style=flat-square" alt="Version 0.4.0" />
  <img src="https://img.shields.io/badge/platform-Windows%20%7C%20macOS%20%7C%20Linux-34d399?style=flat-square" alt="Platform" />
  <img src="https://img.shields.io/badge/token%20overhead-0%20tokens-a78bfa?style=flat-square" alt="Zero Token" />
  <img src="https://img.shields.io/badge/license-MIT-fbbf24?style=flat-square" alt="MIT License" />
</p>

---

## ✨ 核心特性（`v0.4.0`）

### 0. 零外部依赖在线监督学习引擎（Log-Space Bayesian Huber-Ridge + RLS + Conformal）
- **三阶段联合监督回归（无需安装 Python / PyTorch / scikit-learn，原生 C# `<0.15ms` 推理与增量矩阵更新）**：
  - **Model A（`t=0s` 初始指令与上下文回归）**：联合建模工作区 EWMA 锚点、Prompt 长度、多模态附件、长会话上下文深度、本会话耗时惯性 `convEwmaSec`、模型档位、短确认指令（如“开始/继续”）、纯问答与文档/代码/重负载特征。
  - **Model B（`update_steps` 结构化步骤组合回归）**：按 5 类步骤结构占比与领域特征动态校准各步预计耗时，解决轻量文档/PDF 生成被重度代码编译高估的问题。
  - **Model C（执行中途动态剩余时间回归）**：基于实时工具调用密度、长尾已运行风险比、“代码已改待验证 vs 验证已过收尾”状态实时修正剩余耗时。在 558 场真实任务（1,757 个中途检查点）的 Group-5-Fold 交叉验证中，**中途动态剩余中位误差降低 `30.3%`（`110.1s → 76.7s`），规划后总耗时中位误差降低 `13.5%`**。
- **一键本机历史会话离线预训练 + 每次完成自动在线 RLS 更新**：支持运行 `scripts/train-supervised-model.ps1` 在 `<1s` 内从本机历史 `transcript.jsonl` 完成个性化预训练，并在侧边栏实时展示当前任务的 **耗时特征归因**。

### 1. 多任务并发实时监控与零闪烁切换（Multi-Task Concurrent Monitor）
- **并行进度同屏可见**：同时开启多个对话窗口或后台子代理任务时，侧边栏顶部自动展开 **⚡ 多任务并发监控** 卡片，以 **1Hz（每秒）** 同步刷新所有并行任务的迷你进度条、已用时间与预计剩余耗时。
- **黏性防闪烁跟随 + 一键锁定切换**：内置 `stickyActiveConvId` 黏性活跃焦点与手动点击锁定（`📌 已锁定`），彻底解决多任务交替触发 Hook 导致单面板来回闪烁跳变的问题；当某个任务率先完成时，自动无缝切换至仍在运行中的并发任务。

### 2. 四层交互式 MCP App 侧边栏 + 零 Token 对话内联进度条
- **第一层 · 多任务并发监控栏**：并行任务实时列表与一键会话切换。
- **第二层 · 整场任务全局总览**：流光动态主进度条 + 三栏核心指标（`整场预计总耗时` 紧凑 `±5%~9%` 区间 vs 初始基线、`整场累计已耗时` 前后台拆解、`整场预计总剩余` 与置信度/速度系数）。
- **第三层 · 各阶段局部耗时与子阶段拆解**：显示每一步内的 `LLM 推理 / 文件工具 / 终端命令 / 插件协同` 彩色耗时占比条与重试次数。
- **第四层 · 跨插件累计耗时热力条 + 🎯 历史预测准确率自学习账本**：可折叠展示近期已完成任务的 `初始预计 vs 实测总耗时`、对称比率准确率 $\frac{\min(\hat{T}, T)}{\max(\hat{T}, T)} \times 100\%$ 以及本机已自学习的 EWMA 基线数量。
- **对话内嵌零 Token 里程碑进度条**：基于 `PreInvocation` 的 `metadata.user_markdown` 机制，在阶段切换时向聊天流注入单行进度概览（`systemMessage: ""`，**0 Token 消耗、不污染模型上下文**）。

### 3. 1Hz Softplus 连续估算引擎与三原型分离
- **三类任务原型独立基线（3-Archetype Separation）**：自动识别无显式步骤清单的任务类型并隔离 EWMA 历史桶，杜绝重度编码长任务污染轻量问答：
  - `qa_plan`（纯内部思考与方案规划）：自动生成 **2 阶段（`2/2`）** 紧凑预期；
  - `inspect_audit`（只读代码检索与分析）：自动生成 **3 阶段（`3/3`）**；
  - `code_build`（代码编辑、编译测试与部署）或显式 `update_steps`：按步骤语义类别（`research` / `coding` / `verification` / `deployment`）与会话速度系数 $v_{\text{session}}$ 动态加权。
- **连续可导 Softplus 剩余时间曲线 & 单调棘轮保护**：
  $$\hat{R}(t) = \frac{(M - t) + \sqrt{(M - t)^2 + 4\tau^2}}{2} + \text{overrun\_tail}(t)$$
  消除传统分段估算在 $t = M$ 临界点的“剩余时间突跳”，并在编译报错重试期间平滑驻留进度百分比（显示黄色 `⚠️ 错误修复重试修正中` 并扩容剩余余量，绝不出现进度条大幅倒退）。
- **显式长任务目标时长识别**：自动从用户提示词（如 `“压测一个小时”`、`“跑30分钟”`）、`run_command`（`NotificationTimeoutSeconds` / `-DurationMinutes`）及 `schedule` Cron 参数中提取目标总时长锚定基线。
- **双路径手动停止即时零漂移冻结**：同时覆盖 `Stop` 钩子 `USER_CANCELED`（免疫空闲 `browser` 子代理导致的 `fullyIdle: false` 假后台状态）与 LLM 流式思考中途强停（非阻塞检测 `transcript.jsonl` 末尾 `"status":"CANCELED"`），1 秒内立即冻结计时器。
- **UI 无感自动热更新**：内置 `_uiVersion` / `_hotReloadHtml` 检测，升级插件代码后已打开的侧边栏面板 1 秒内自动原地热刷新。

---

## 📊 实测准确率与基准验证

完整测试方案与逐秒采样轨迹详见：
- [1Hz 物理墙钟实测与曲线校准报告 (`reports/REALTIME_TEST_REPORT.md`)](reports/REALTIME_TEST_REPORT.md)
- [50 分钟跨轮真实会话计时审计 (`reports/real-conversation-calibration.md`)](reports/real-conversation-calibration.md)
- [1 小时 22,202 事件高并发浸泡压测报告 (`reports/stress-test-latest.md`)](reports/stress-test-latest.md)

| 实测场景 | 核心指标 | 校准前 | `v0.2.5 / v0.3.0` 实测 | 结果 |
| :--- | :--- | :---: | :---: | :---: |
| **16s 纯内部思考规划**（0 中间钩子，1Hz 采样） | 显示进度 vs 物理 $t/T$ 对角线 `RMSE` | `39.76%` | **`1.88%`** | ✅ 极优 |
| **16s 纯内部思考规划** | 中点预计总耗时 vs 真实 `16.2s` | `58s` (`258%` 误差) | **`16s` (`15s–17s`，误差 `1.2%`)** | ✅ 极优 |
| **26s 四步开发 + 步骤超时 + 编译报错重试** | 显示进度 vs 物理 $t/T$ 对角线 `RMSE` | `20.56%` | **`4.04%`** | ✅ 优秀 |
| **26s 四步开发 + 编译报错重试** | 报错期间进度百分比倒退次数 | `1 次` (`60%→36%`) | **`0 次` (`65%→66%→67%→79%`)** | ✅ 零倒退 |
| **手动点击红色停止按钮**（`Stop` 钩子 + 流中断双路径） | 停止后连续 4 秒监控计时器漂移 | `+4s`（持续跳秒） | **`0s`（立即冻结为 `canceled`）** | ✅ 零漂移 |
| **3 会话并行运行测试** | 同屏实时推进 + 完成自动切活跃任务 | 仅单任务来回闪烁 | **`3/3` 同屏 1Hz 推进 + 零闪烁** | ✅ 通过 |

---

## 🏗️ 系统架构

```mermaid
flowchart LR
  subgraph AGY["Antigravity Runtime (Multi-Session)"]
    LoopA["Session A / Main Agent"]
    LoopB["Session B / Parallel Task"]
    ChatUI["Chat Stream (Zero-Token user_markdown)"]
    PaneUI["Side Pane MCP App (ui://task-eta/app.html)"]
  end

  subgraph Plugin["task-eta v0.3.0"]
    Hooks["hooks.json (6 Lifecycle Events)"]
    Collector["Native C# / Python Collector"]
    Store[("${PLUGIN_DATA}<br/>state/*.json + ewma.json + accuracy_log.jsonl")]
    McpSrv["eta-mcp-server<br/>(1Hz Softplus Interpolation + Multi-Task Aggregator)"]
    Priors["profiles/plugin-priors.json"]
  end

  LoopA & LoopB -->|"stdin JSON"| Hooks --> Collector
  Priors --> Collector
  Collector -->|"atomic write"| Store
  Collector -->|"milestone user_markdown"| ChatUI
  Store --> McpSrv
  McpSrv <-->|"SEP-1865 postMessage (1s live poll + hot-reload)"| PaneUI
```

---

## 🤝 主流 Antigravity 插件无缝对接

详细对接规范请参阅 [docs/PLUGIN_ECOSYSTEM_INTEGRATION.md](docs/PLUGIN_ECOSYSTEM_INTEGRATION.md)：

- **纯旁路零侵入 Hook**：绝不篡改 `PreToolUse` / `PostToolUse` 参数或返回值，与 GemCAD、Netlify、Vercel、Cloudflare、Supabase、Chrome DevTools、Context7 等所有插件零冲突链式共存。
- **侧边栏礼让（`aux_pane` Coexistence）**：不强制抢占侧边栏焦点，避免顶掉 `CAD Viewport` 或浏览器预览；可随时在右上角 `... -> Plugins > Task ETA` 或聊天框发送“打开 Task ETA 面板”呼出。
- **开放外部子进度协议**：第三方长脚本或插件可调用 `eta_report_progress(percent, label)` 实时注入精确子步骤进度。

---

## 🚀 快速安装与验证

### 方式一：Antigravity CLI 安装
```bash
agy plugin install https://github.com/sanshibro/antigravity-task-eta
```

### 方式二：本地一键编译与全局安装（Windows PowerShell，零外部依赖）
无需预先安装 Python 或 Node.js，脚本会自动调用 Windows 内置 `.NET Framework csc.exe` 编译原生二进制（Hook 耗时 `~60ms`）并安装至 `%USERPROFILE%\.gemini\config\plugins\task-eta`：

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\install-global.ps1
```

### 运行完整自动化回归套件
```powershell
# 1. 基础冒烟测试
powershell -ExecutionPolicy Bypass -File .\scripts\test-smoke.ps1

# 2. 多任务并发推进与历史准确率账本验证
powershell -ExecutionPolicy Bypass -File .\scripts\test-multitask-and-ledger.ps1

# 3. 本机历史真实会话 5 折交叉验证与监督学习预训练 (<1s)
powershell -ExecutionPolicy Bypass -File .\scripts\train-supervised-model.ps1

# 4. 四大场景 1Hz 物理墙钟曲线实测 (~58s)
powershell -ExecutionPolicy Bypass -File .\scripts\realtime-curve-benchmark.ps1
```

---

## 📂 目录结构

```text
antigravity-task-eta/
├── plugin.json                              # Antigravity 插件清单 (v0.3.0)
├── hooks.json                               # 6 大生命周期事件采集配置
├── mcp_config.json                          # 本地 Stdio MCP Server 与 MCP App 注册
├── eta-collector / eta-collector.cmd        # 跨平台极速 Hook 启动器
├── eta-mcp-server / eta-mcp-server.cmd      # 跨平台 MCP Server 启动器
├── assets/logo.svg                          # 适配深浅色主题的矢量图标
├── profiles/plugin-priors.json              # 内置工具与主流插件耗时先验表
├── rules/AGENTS.md                          # 轻量级多步任务步骤锚定规则
├── skills/task-eta/SKILL.md                 # 按需激活的进度看板与校准技能
├── src/
│   ├── collector/Collector.cs & collector.py        # 双平台生命周期采集与 Softplus 估算引擎
│   ├── server/EtaMcpServer.cs & eta_mcp_server.py   # 1Hz 实时插值、多任务聚合与热更新 MCP 服务
│   └── ui/app.html                                  # 四层响应式侧边栏看板 (含并发切换与准确率账本)
├── scripts/
│   ├── build-windows.ps1                    # Windows 零依赖原生编译脚本
│   ├── install-global.ps1                   # 全局插件目录热更新安装脚本
│   ├── test-smoke.ps1                       # 端到端冒烟测试
│   ├── test-multitask-and-ledger.ps1        # 多任务并发与准确率账本自动化测试
│   ├── realtime-curve-benchmark.ps1         # 1Hz 物理墙钟四场景曲线基准测试
│   └── stress-test.ps1                      # 高并发长时间浸泡压测脚本
├── reports/
│   ├── REALTIME_TEST_REPORT.md              # 1Hz 曲线校准与停止冻结实测报告
│   ├── realtime-curves.json                 # 1Hz 逐秒原始采样轨迹数据
│   ├── real-conversation-calibration.md     # 50 分钟跨轮真实会话计时校准报告
│   └── stress-test-latest.md                # 1 小时 22,202 事件压测报告
└── docs/
    ├── DEVELOPMENT_PLAN.md                  # 架构与算法设计文档
    ├── PLUGIN_ECOSYSTEM_INTEGRATION.md      # 主流开源插件生态对接矩阵
    └── STRESS_TEST_GUIDE.md                 # 压测与真实会话校准指南
```

---

## 📄 开源协议

本项目基于 [MIT License](LICENSE) 开源，欢迎提交 Issue 与 PR！
