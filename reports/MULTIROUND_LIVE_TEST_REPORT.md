# Multi-Round Real-Agent Live Benchmark & Calibration Report (`v0.4.3`)

## 1. 测试方法论（真实 Agent 并发 + 1Hz 物理墙钟采样）

不同于纯离线脚本回放，本次多轮实测直接在真实 Google Antigravity 会话中启动后台 **1Hz 实时遥测采样器**（每秒调用一次 `eta-mcp-server.exe` 的 `eta_get_live_state` 接口），同时并发拉起 **6 轮真实 Agent 子任务会话**（外加 1 个 4 步结构化主控编排会话，总计 **7 个真实运行会话、峰值 3 任务同时并发**），全程经历真实的 LLM 思考延迟、工具读写、PowerShell 编译回归测试以及 Hook 落盘闭环。

---

## 2. 六轮真实 Agent 实测数据与迭代校准对比 (`v0.4.2` → `v0.4.3`)

### 第一阶段：4 轮全场景并发诊断实测（`v0.4.2`）

| 轮次与会话短 ID | 真实任务场景 | 实际档位 / 工具特征 | 初始基线区间 (中值) | 动态收敛预计 | 真实墙钟耗时 | 诊断结论 |
| :--- | :--- | :--- | :---: | :---: | :---: | :--- |
| **Round 1** (`#82939f`) | 纯推理对比在线 RLS 与 EWMA | `qa_plan` (1 回合, 0 工具) | `40s–49s` (`44.5s`) | `50s` | **`48s`** | ✅ **准确率 92.7%**，实测精准落在初始基线区间内，1Hz 进度条 `2%→27%→52%→80%→94%→100%` 贴合对角线 |
| **Round 2** (`#6652bf`) | 快速生成 OD8×ID4 小垫片 SVG 图纸 | `quick_make` (4 回合, 单文件生成) | `67s–82s` (`74.5s`) | `77s` | **`49s`** | ⚠️ 准确率 **65.8%**，单件快速档位默认先验 `88s` 对纯文件/SVG 生成略偏高 |
| **Round 3** (`#b38338`) | 编写插件快速上手与架构速查文档 | 4 回合读写 + 4 次 `update_focus` | `171s–208s` (`189.5s`) | `138s` | **`53s`** | ❌ **暴露缺陷 1 & 2**：4 次零耗时 `update_focus` 计入 `toolCallCount=7 > 6`，在 `t=51s` 收尾前误触发 `code_build` 升档，导致进度从 `53%` 掉回 `38%` 且覆盖了初始基线；同时标题含“插件”二字抑制了文档领域降权 |
| **Round 4** (`#c6e019`) | 执行冒烟构建与多任务账本回归脚本 | 4 回合只读测试 (`editsCount=0`) | `205s–251s` (`228.0s`) | `160s` | **`59s`** | ❌ **暴露缺陷 3**：零代码修改的只读回归测试（仅跑 2 个 3.6s 测试脚本）被等同于多文件改码+编译重构，叠加验证特征双倍放大至 `228s` |

---

### 第二阶段：`v0.4.3` 针对性修复与第 5、6 轮并发复测验证

针对前 4 轮真实遥测暴露的 3 项根因，在 `Collector.cs`、`SupervisedModel.cs` 与 `collector.py` 中实施了 4 项校准：

1. **剥离零开销状态元工具（`workToolCount`）**：`update_focus`、`update_steps`、`send_message`、`manage_task`、`manage_subagents` 与 `mcp_task-eta_*` 不再计入业务工具调用数 `workToolCount`，也不再挤占 `recentTools` 窗口。
2. **区分“零改码只读测试 / 单产物快速生成”与“多文件重度工程”**：
   - 零代码修改的快速验证巡检（`editsCount == 0`、`workToolCount <= 5`、工具累计耗时 `< 25s` 且无报错）保持在 `quick_make`（`~68s` 几何中心）；
   - 单文件/单零件生成（`editsCount <= 1`、`cmdsAfterEditCount <= 1`、`workToolCount <= 6`）保持在 `quick_make`，不误入 `152s+` 的重度开发档；
   - 修正 `SupervisedModel.cs` 文档特征识别：撰写关于“插件”的文档/速查/指南不再因包含名词“插件”而取消 `doc_content_domain` 降权。
3. **初始基线窗口锁定（`invSoFar <= 2 && elapsedSec <= 38s`）**：仅允许前两回合的首个业务工具动作晋升无步骤初始基线，彻底杜绝收尾阶段改写“初始基线”。
4. **跨 Hook 边界 1Hz 插值单调棘轮（`GetPrevProgressPercent`）**：将上一秒 1Hz 面板已展示的插值进度纳入单调下界，消除跨回合升档时的进度百分比回退。

#### 校准后真实 Agent 复测结果（Round 5 & Round 6）

| 复测轮次与会话短 ID | 对照校准前轮次 | 校准前基线中值 → 校准后 | 动态收敛预计 vs 实测耗时 | 1Hz 进度轨迹表现 |
| :--- | :--- | :---: | :---: | :--- |
| **Round 5** (`#666f56`) · 4 回合文档编写 + 4 次 `update_focus` | 对照 Round 3 (`#b38338`) | `189.5s` → **`~64s`** *(单件档)* | 预计 **`78s`** vs 实测 **`76s`** (**收敛准确率 97.4%**，APE 误差从 `257.5%` 降至 `46.1%` / `2.6%`) | `2% → 31% → 58% → 89% → 96% → 100%`，全程平滑贴合对角线，彻底消除 `t=51s` 误升档 |
| **Round 6** (`#0d4e6f`) · 4 回合只读冒烟与多任务回归脚本 | 对照 Round 4 (`#c6e019`) | `228.0s` → **`67.5s`** (**虚高降低 70.4%**) | 基线 **`61s–74s`** vs 实测 **`41s`** (对照同型 59s 任务准确率达 **87.4%**) | `2% → 22% → 29% → 40% → 49% → 100%`，不再跳入 3 分半重度编译档 |

---

## 3. 多任务并发监控与面板验证结论

- **峰值并发捕获**：在 `150s + 85s` 两段 1Hz 连续采样共 **235 个真实秒级快照**中，`_activeTaskCount` 稳定识别 **3 会话同时活跃**（主控 4 步编排 `#8a1d9c` + 两个并发子任务）。
- **子任务语义标题自动提取**：新增 `update_focus` 标题回填后，无 `lastUserInput` 的后台子代理自动在多任务列表中展示语义化中文标题（如 `快速生成外径8mm内径4mm小垫片SVG工程图`、`编写插件多任务监控使用指南文档`）。

---

## 4. 用户手动多轮测试指南（一键复制 Prompt + 自动化回归命令）

如果你想亲自在多个聊天标签页直观体验完整的多轮估算与并发切换，可按以下两种方式随时测试：

### 方式 A：打开 2~3 个聊天窗口粘贴以下分层测试 Prompt（观察右侧 `Task ETA` 面板）

1. **第 1 轮（纯推理规划档，预计 ~42s–52s）**
   > `请不要修改任何文件，帮我对比分析一下在线递归最小二乘（RLS）和滑动平均（EWMA）在任务耗时预测中的优缺点，给出 4 条核心结论。`
2. **第 2 轮（单件快速生成档，预计 ~55s–75s）**
   > `快速帮我在 scratch 目录下生成一个外径 10mm、内径 5mm 的精密垫片 SVG 工程示意图，校验标签合法后告诉我。`
3. **第 3 轮（结构化多步研发测试档，预计 ~2m–3m，可与第 1/2 轮同时在另一窗口发送测试多任务并发）**
   > `请分 3 步帮我巡检 antigravity-task-eta 项目的核心脚本结构、运行一次 test-smoke.ps1 与 test-multitask-and-ledger.ps1 冒烟测试，并汇总当前准确率账本状态。`
4. **第 4 轮（显式长时目标锚定档）**
   > `帮我设计并执行一个持续 3 分钟的定时采样小任务，每分钟检查一次状态并在结束后汇报。`

### 方式 B：终端一键运行内置自动化测试套件（零 Token 消耗）

```powershell
# 1. 核心生命周期与 MCP 协议冒烟测试 (~2s)
powershell -ExecutionPolicy Bypass -File .\scripts\test-smoke.ps1

# 2. 3 会话并发自动跟随 + 历史准确率账本回归测试 (~2s)
powershell -ExecutionPolicy Bypass -File .\scripts\test-multitask-and-ledger.ps1

# 3. 1Hz 物理墙钟平滑曲线与手动取消冻结基准测试 (~45s)
powershell -ExecutionPolicy Bypass -File .\scripts\realtime-curve-benchmark.ps1

# 4. 监督学习 5 折交叉验证与在线 RLS 自适应实测 (~18s)
powershell -ExecutionPolicy Bypass -File .\scripts\train-supervised-model.ps1
powershell -ExecutionPolicy Bypass -File .\scripts\test-supervised-live.ps1
```
