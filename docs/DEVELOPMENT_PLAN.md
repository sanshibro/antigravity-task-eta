# Antigravity 任务进度条与剩余时间（ETA）插件开发方案

## 1. 背景与核心挑战

在 Google Antigravity 中执行复杂工程任务（如多文件重构、全栈部署、CAD/CAE 仿真求解、跨插件工作流）时，任务耗时从十几秒到十余分钟不等。与传统文件下载不同，AI Agent 任务的剩余时间具有**非确定性**：
1. **步骤异构性**：读取文件只需 `<1s`，而调用编译器、测试套件、云端部署或有限元求解器可能需要 `30s ~ 180s`。
2. **动态分支与重试**：测试失败或编译报错会触发额外的“诊断 → 修改 → 重跑”循环。
3. **人工等待干扰**：权限审批弹窗或 `ask_question` 期间用户可能离开电脑，若计入耗时会导致统计严重失真。
4. **Hook 同步阻塞约束**：Antigravity 的 `hooks.json` 在主循环同步执行，采集脚本若启动缓慢会拖慢每一步工具调用。

因此，本插件的目标不是给出“虚假的精确秒表”，而是构建一套**低延迟（<20ms）、零 Token 污染、在线自校准的概率区间进度条系统**。

---

## 2. 进度条展现方案设计（双轨制 UI）

为了兼顾“不打断心流”与“深度可观测性”，采用**双轨制进度条展现**：

### 2.1 轨道 A：对话流内嵌零 Token 里程碑进度条
- **技术路径**：利用 `PreInvocation` Hook 输出 `injectSteps` 中的 `systemMessage` 结构：
  - 将 `systemMessage.systemMessage` 设为空字符串 `""`（模型侧不可见，**零上下文 Token 消耗**）。
  - 将进度条 Markdown 写入 `systemMessage.metadata.user_markdown`（Antigravity UI 直接内联渲染给用户）。
- **防刷屏节流策略（Idempotent Milestone Gating）**：
  - 有 `update_steps` 时：仅当 `doneSteps / totalSteps` 发生变化（即刚完成一个步骤进入下一阶段）时渲染一次。
  - 无 `update_steps` 时：仅当任务持续运行超过 `45s` 后，按每 `45s` 时间桶渲染一次。
- **视觉样式**：
  - 正常态：`⏳ **任务进度** ██████████░░░░░░ **62%** (3/5 · 执行单元测试) · 已耗时 **1m 10s** · 预计剩余 **~40s – 1m 15s** *(置信度: 高)*`
  - 报错重试态：`⚠️ **任务进度** ████████░░░░░░░░ **52%** (错误修复重试中) · 已耗时 **1m 35s** · 预计剩余 **~1m 05s – 2m 20s** *(置信度: 中)*`

### 2.2 轨道 B：MCP App 实时交互式进度条面板（`ui://task-eta/app.html`）
- **技术路径**：遵循 SEP-1865 `@modelcontextprotocol/ext-apps` 规范，单文件内联 HTML/CSS/JS（零外部 CDN 请求，离线可用），自适应宿主亮色/暗色主题变量（`--color-background-primary` 等）。
- **四大核心视觉模块**：
  1. **主进度条 + 动态 ETA 胶囊**：带流光动画的平滑进度条，异常重试时自动切换琥珀色警示态，完成时切换翠绿色完成态。
  2. **分步瀑布流列表（Step Waterfall）**：实时同步 `update_steps` 中每一步的状态图标（✅/🔄/⬜）、语义分类标签与单步实际耗时。
  3. **跨插件与工具耗时热力条（Stacked Telemetry Bar）**：直观展示 `LLM Thinking`、`Shell & Commands`、`Core Tools` 以及各个已启用插件（如 `Plugin: cad`、`Plugin: netlify`、`Plugin: supabase`）的耗时占比。
  4. **双入口按需挂载**：同时声明对话内联非滚动卡片（`scrollable: false`）及 `aux_pane` / `global` 入口，由用户按需打开，绝不自动强弹覆盖其他插件面板。

---

## 3. 三层渐进式 ETA 估算模型

### 3.1 第一层：基于 `update_steps` 的语义加权模型（主模型）
1. **步骤语义分类**：通过双语关键词将每个步骤归入四类基准先验（并随本机历史 EWMA 动态更新）：
   - `research`（调研/读取/分析）：基准均值 $18\text{s}$，$P_{80} = 35\text{s}$
   - `coding`（编写/实现/重构）：基准均值 $35\text{s}$，$P_{80} = 65\text{s}$
   - `verification`（编译/测试/验证/仿真）：基准均值 $45\text{s}$，$P_{80} = 95\text{s}$
   - `deployment`（部署/推送/发布）：基准均值 $28\text{s}$，$P_{80} = 55\text{s}$
2. **会话速度因子 $v_{\text{session}}$**：
   $$v_{\text{session}} = \text{clamp}\left(\frac{\sum_{i \in \text{done}} T_{\text{actual}, i}}{\sum_{i \in \text{done}} \hat{T}_{\text{prior}, i}},\ 0.5,\ 2.5\right)$$
   自动适应当前所选模型（如 Flash vs Pro）的当日响应速度以及当前项目的机器负载。
3. **剩余时间与防卡死尾部分布**：
   - 若当前进行中步骤已耗时 $t_{\text{cur}} < \hat{T}_{\text{cur}} \cdot v_{\text{session}}$，剩余期望为 $\hat{T}_{\text{cur}} \cdot v_{\text{session}} - t_{\text{cur}}$；
   - 若当前步骤超时（$t_{\text{cur}} \ge \hat{T}_{\text{cur}} \cdot v_{\text{session}}$），自动切换为重尾延展估计 $\max(8\text{s},\ 0.35 \cdot t_{\text{cur}})$，彻底杜绝传统进度条“卡在 99% 剩余 0 秒”的反直觉体验。
4. **错误重试惩罚项**：
   - 当 `PostToolUse` 捕获非空 `error` 时，记录连续错误数 $k$，动态补偿修复开销：$+20k$ 秒（下限）与 $+45k$ 秒（$P_{80}$ 上限）。

### 3.2 第二层：轨迹状态机 + 条件生存估计（无步骤清单时的降级模型）
当任务未调用 `update_steps` 时：
- 根据近期工具序列识别阶段（`上下文探索期` → `代码编写期` → `构建验证期` → `插件协同执行期`）。
- 读取该 `modelName` 历史完整轮次耗时的 EWMA 均值 $\hat{T}_{\text{turn}}$，结合已活跃耗时给出条件剩余区间，并将置信度标记为 `低`（若有外部精确子进度上报则提升为 `中`）。

### 3.3 第三层：EWMA 在线校准与人工空闲剔除
- **在线更新**：每次 `PostInvocation`、`PostToolUse`、`Stop` 结束时，按 $\hat{x}_{\text{new}} = 0.3 \cdot x_{\text{sample}} + 0.7 \cdot \hat{x}_{\text{old}}$ 更新 `${PLUGIN_DATA}/history/ewma.json`（按 `model:<name>`、`tool:<name>`、`cmd:<prefix>` 分桶）。
- **人工等待剔除**：相邻两次生命周期事件间隔若超过 `120s`（例如等待人工点击权限确认或回答问题），自动截断空闲时间，不计入 `activeElapsedMs` 与历史基准库。

---

## 4. 性能与跨平台工程方案

- **Windows 原生零依赖极速启动**：使用系统自带的 `.NET Framework csc.exe` 编译为 ~16KB 原生可执行文件（`bin\eta-collector.exe` 与 `bin\eta-mcp-server.exe`），避免每次工具调用启动重型解释器。
- **macOS / Linux 零第三方依赖运行**：提供纯标准库实现的 Python 3 采集器与 Stdio MCP Server，无需 `pip install` 即可开箱运行。
- **原子文件读写**：所有状态更新采用 `.tmp` 写入 + 原子替换（`File.Move` / `os.replace`），确保侧边栏高频轮询时绝不读到半截 JSON。

---

## 5. 演进路线图（Roadmap）

- **Phase 1（已完成 MVP）**：
  - [x] 标准 Antigravity 插件目录结构（`plugin.json`、`hooks.json`、`mcp_config.json`、`rules/`、`skills/`）
  - [x] 跨平台生命周期采集器与三层渐进式 ETA 算法
  - [x] 对话流零 Token 内联进度条 + 交互式 MCP App 进度条面板
  - [x] 主流插件耗时先验库与开放子进度桥接接口 `eta_report_progress`
- **Phase 2（精准度与多代理升级）**：
  - [ ] 解析 `invoke_subagent` 与 `/swarm` 子会话树，支持父子任务嵌套进度条聚合展示
  - [ ] 按工作区（Workspace Hash）隔离存储 `npm test` / `cargo build` / `pytest` 等命令级耗时分位数（P50/P80/P95）
- **Phase 3（复盘分析与生态扩展）**：
  - [ ] 增加历史任务耗时复盘视图（识别项目的慢速工具瓶颈与高重试环节）
  - [ ] 支持可选的任务完成桌面通知或 Webhook 回调（衔接 Zapier / Slack / Linear）
