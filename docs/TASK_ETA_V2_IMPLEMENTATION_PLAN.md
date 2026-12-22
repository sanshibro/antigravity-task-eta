# Antigravity Task ETA 2.0 技术实施方案（供架构与算法审阅版）

> **文档目的**：本方案针对开源插件 `antigravity-task-eta`（Google Antigravity 实时任务进度条与剩余耗时估算插件）在 `v0.1 ~ v0.6` 真实用户实测中暴露出的核心预测瓶颈，提出 **Task ETA 2.0（「物理上下文冷启动 + 零侵入 Agent 早鸟轮数锚定 × 本地 Token 吞吐秒表」）** 完整重构方案。请审阅 AI 重点从**系统无侵入性、信息论可辨识性、数学自洽性与边界失效模式**四个维度进行挑刺与评估。

---

## 1. 宿主平台约束与 `v0.1 ~ v0.6` 真实失败复盘

### 1.1 Google Antigravity 插件运行机制与物理边界
审阅本方案前需明确宿主环境（Google Antigravity Desktop / IDE）的 5 个硬约束：
1. **生命周期 Hooks（短进程旁路机制）**：
   - 宿主在 `SessionStart`、`PreInvocation`（每轮 LLM 推理开始前）、`PostInvocation`、`PreToolUse`、`PostToolUse`、`Stop` 六个节点拉起外部可执行文件 `bin/eta-collector.exe`（Windows 原生 C# 编译二进制，要求单次执行 `< 100ms`），通过 `stdin` 传入 JSON（含 `conversationId`、`invocationNum`、`modelName`、`lastUserInput`、`toolCall`、`terminationReason`、`fullyIdle`），落盘状态至 `plugin_data/task-eta/state/<convId>.json`。
2. **流式推理期的 Hook 真空盲区（Observability Blind Spot）**：
   - 在单次 `PreInvocation` 到下一个 `PreToolUse`/`PostInvocation` 之间（高阶推理模型如 `Gemini Carbon High` 单轮深度思考或输出 30k Token SVG/代码时可持续 **`30s ~ 260s`**），**宿主不会触发任何中间流式 Hook**。
3. **本地可读的确定性物理遥测（Local Disk Telemetry）**：
   - 会话日志 `brain/<convId>/.system_generated/logs/transcript.jsonl` 在每轮完成后实时追加 JSON 行，包含精确的 `input_tokens`、`cache_read_tokens`、`output_tokens`、`model`、时间戳以及用户中途点击取消时的 `"status":"CANCELED"` 标记；
   - `.user_uploaded/` 目录保存了用户本场上传的图片、PDF、STEP、压缩包等实体文件。
4. **右侧面板 1Hz 实时看板（MCP App）**：
   - `bin/eta-mcp-server.exe` 通过长驻 stdio JSON-RPC 提供 `ui://task-eta/dashboard.html`（`src/ui/app.html`），前端每秒调用一次 `eta_get_live_state` 获取所有并发会话的 1Hz 插值进度与剩余时间。
5. **内置工具 vs 插件 Lazy MCP 工具的关键差异**：
   - 插件自定义的 MCP 工具（如 `eta_report_progress`）在宿主体内属于 **Lazy-loaded 工具**——新会话首次调用前，Agent 必须先额外调用一次 `read_file` 读取工具 Schema 文件，且调用记录会写入对话上下文；
   - 相反，`update_focus(focus)` 与 `update_steps(steps)` 是宿主的 **Eager 原生内置状态工具**，Agent 在所有多步任务（`3+` 工具调用）中**本来就会与首个业务工具并行调用它们**（零额外回合延迟、仅返回 `"OK"`）。

---

### 1.2 为什么 `v0.1 ~ v0.6`（纯外部黑盒关键词 + 回归模型）在真实开发中频频失准？

基于本地 **573 场历史完整任务**与最近 **59 场真实日常开发账本（`accuracy_log.jsonl`）** 的复盘，纯外部黑盒方案存在 5 个无法靠调参修复的结构性死穴：

| 真实失准案例（来自本地实测账本） | 实际总耗时 | 旧版黑盒预估 | 准确率 | 暴露出的底层架构死穴 |
| :--- | :---: | :---: | :---: | :--- |
| `192.168.1.113 帮我ssh他` vs `连NUC找一两个月前的动捕遥控脚本` | `90s` vs **`892s` (14m52s)** | 同猜 `~260s`（或 `90s`） | `10.1% ~ 34.4%` | **同词异构（10 倍方差）**：同样包含 `ssh/nuc`，简单连通检查只需 2 轮，跨压缩包考古翻找需 12+ 轮，外部 C# 正则无语义与现场感知能力 |
| `结合本机两段起飞 MP4 视频与日志分析柔性臂弯曲`（4 步 `update_steps`） | **`1829s` (30m29s)** | `339.5s` (5m39s) | `18.6%` | **步骤粒度盲区**：同样是 4 个步骤标题，普通改代码每步 `~60s`，而 `ffmpeg` 抽高清视频帧 + 多图物理推导每步 `~450s` |
| `一键启动雷达录包的命令是啥laizhe` | **`30s`** | `78.5s` | `38.2%` | **口语/拼音击穿正则**：用户打拼音 `laizhe` 未带问号且调了 1 次读文件，黑盒规则误判为常规生成任务 |
| `两次加臂起飞 MP4 起飞过程分析...` | `5593s` (1.5h) | **`29656s` (8.2h!)** | `18.9%` | **目标时长正则误伤**：`ParseExplicitTargetSeconds` 从命令参数或日志文本中误提取数字当成“用户要求压测 8 小时” |
| `帮我画一个鹈鹕骑自行车`（单轮输出 31k Token SVG） | `302s` (5m02s) | 开局 `53s`，`t=92s` 卡在 `91% / 剩9s` | `17.7%` | **流式长思考假收敛**：单次无 Hook 思考超预期时，线性倒计时在 `90%+` 处卡死三分半钟 |

---

## 2. Task ETA 2.0 核心设计目标与红线

1. **全程保留直观的 `0% → 100%` 时间进度条与具体分秒倒计时**：
   - 开发者装插件的核心诉求是在发完任务后随时扫一眼**“当前走到百分之几、大概还剩几分几秒”**，以便决定是原地等 30 秒还是切出去写别的代码。
   - **产品红线**：严禁为了规避误差而隐藏进度条（例如不能在 30 秒任务里一直显示“探测中…”直到结束，也不能在 15 分钟任务的前 12 分钟只给模糊文字标签、等到最后 2 分钟才出倒计时）。
2. **前 15~45 秒（任务前 5% 黄金窗口）快速锁准量级**：
   - 第 `0s` 按下回车即刻给出基于物理上下文体积的起步进度条；
   - 第 `15s ~ 45s`（Agent 完成第 1 轮现场查看、发出首个工具调用时），利用 Agent 的现场态势判断 + 本地实测 Token 吞吐率将整场总耗时迅速锁定到真实区间。
3. **100% 零打扰 AI 自主运行（Zero Intrusion）**：
   - **0 次额外工具调用**、**0 次 Lazy MCP Schema 读取**、**0 毫秒额外回合延迟**；
   - 严禁与 CAD、Browser Subagent、Swarm、SSH 等任何第三方插件或系统规则产生工具调用冲突；即使禁用或卸载本插件，AI 行为也 100% 不受影响。
4. **物理与算术强自洽**：
   - 面板百分比 `progressPercent` 必须始终与 $\frac{\text{elapsedSec}}{\text{totalPointSec}}$ 及步骤完成度算术自洽，单调平滑推进（无回退跳变、无未落盘先冲上 90%+）。

---

## 3. Task ETA 2.0 三级接力总体架构

### 3.1 时序与数据流架构图

```mermaid
sequenceDiagram
    participant U as 开发者 (Chat)
    participant H as Antigravity Host (Agent)
    participant C as eta-collector.exe (旁路 Hook <30ms)
    participant T as transcript.jsonl & .user_uploaded
    participant S as eta-mcp-server.exe (1Hz 引擎)
    participant P as 右侧 Task ETA 面板 (app.html)

    U->>H: 发送任务 Prompt (t = 0s)
    H->>C: PreInvocation (invNum = 0)
    C->>T: 读取当前会话 ContextTokens + 扫描新上传媒体体积 (.mp4/.pdf)
    C-->>S: 落盘 Stage-1 物理冷启动基线 (t=0s 即刻生成进度条与倒计时)
    S-->>P: 1Hz 渲染: 2% → ... | 预计剩余 ~Xm Ys

    Note over H: 第 1 轮思考结束 (t ≈ 15s~40s，长任务刚起步 <5%)
    H->>C: PreToolUse: 原生 update_focus("... [~8t!]") + 业务工具并行调用
    C->>C: 解析尾标 K_rem=8, weight=heavy + 剥离尾标保留纯净标题
    C->>T: 读取刚落盘的 Turn-1 真实 input/output_tokens 与耗时
    C-->>S: 落盘 Stage-2 早鸟锁定总耗时 = β * K_rem * τ_turn + T_tool
    S-->>P: 第 20~40s 即锁定真实总工期与 0%→100% 刻度

    loop 第 2..N 轮自主执行 (t = 40s → 完成)
        H->>C: PreToolUse / PostToolUse / PreInvocation
        C->>T: 增量读取最新 Token 吞吐耗时，自动递减 K_rem (或接收新 [~Kt] 修正)
        S-->>P: 1Hz 帕累托生存平滑倒数 (ask_question 期间自动冻结停表)
    end

    H->>C: Stop (fullyIdle = true)
    C-->>S: 100% 完成收尾 · 更新模型单轮配速 EWMA 与乐观校准系数 β
```

---

### 3.2 第一级（`t = 0s ~ 20s`）：基于物理上下文体积的冷启动估计器

在 Agent 尚未发出第一个工具调用前的 15~30 秒窗口（对于 1 轮问答而言这就是全部生命周期），摒弃脆弱的纯关键词匹配，改由 C# 在 `PreInvocation(invNum = 0)` 时直接读取 **3 项硬物理特征**（耗时 `< 3ms`）：

1. **会话真实上下文 Token 量（$C_{\text{tok}}$）**：
   - 从 `brain/<convId>/.system_generated/logs/transcript.jsonl` 尾部 32KB 读取最近一条 `MODEL` 记录的 `input_tokens + cache_read_tokens`（新会话记为 `15,000`）。实测表明 `Carbon High` 在 `180k` 上下文下的单轮首字与推理延迟比 `20k` 上下文高 `1.6x ~ 2.3x`。
2. **多模态与重型文件物理扫描（$M_{\text{media}}$）**：
   - 检测 `lastUserInput` 引用的本地路径扩展名及 `brain/<convId>/.user_uploaded/` 中近 2 分钟内新增文件的类型与字节大小：
     - 视频文件（`.mp4/.mov/.avi/.mkv`）或 `.bag` 录包 → 重度多模态抽帧特征；
     - 二进制文档/工程图（`.pdf/.docx/.xlsx/.step/.sldprt`） → 结构解析特征；
     - 纯短文本且无文件引用、字数 `< 35` → 默认按 `1 ~ 1.5` 轮快速响应起算（如 `"启动雷达录包命令是啥laizhe"` 在 `t = 0s` 直接预估 `~32s–45s`，进度条在 30 秒内平滑走满 `100%`）。
3. **模型实测单轮基准秒数（$\tau_{\text{1-turn}}(m)$）**：
   - 按 `modelName` 分桶维护真实的单轮纯推理中位耗时（如本地实测 `gemini-4-carbon-high` $\approx 42\text{s}$，`gemini-4-neon-high` $\approx 25\text{s}$，`flash` $\approx 10\text{s}$）。

---

### 3.3 第二级（`t = 15s ~ 45s`）：零打扰 `update_focus` 尾标顺风车协议（Piggyback Micro-Tag Protocol）

这是解决“同词异构（90s SSH vs 15m SSH）”与“步骤粒度差异（4m 四步 vs 30m 四步）”的核心机制。

#### （1）协议语法规范
不新增任何工具调用，仅在插件 `rules/AGENTS.md` 中添加一条极简轻量约定：
- **1~2 轮即可直接答完的简单问答/单步查询**：**不调用** `update_focus`，保持 **0 Token 零开销**；
- **需要 3 次以上工具调用的多步开发/排障/分析任务**：当 Agent **原本就要并行调用系统原生 `update_focus`** 时，在 `focus` 字符串末尾附带一个微标签：

```text
格式: [~<K>t<Flags>+<ToolSec>s]
正则: \[~(\d{1,2})t([!?]*)(?:\+(\d{1,4})s)?\]\s*$
```

| 尾标示例 | 字段拆解 | 物理含义 |
| :--- | :--- | :--- |
| `[~5t]` | `K_rem = 5`, `weight = normal`, `uncertain = false` | 路径明确，预计还需约 **5 个**常规思考+工具回合 |
| `[~10t!]` | `K_rem = 10`, `weight = heavy (!)`, `uncertain = false` | 重度推理（多张高清图/视频帧分析/手写长代码或复杂 SVG），单轮耗时按重度系数放大 |
| `[~8t?]` | `K_rem = 8`, `weight = normal`, `uncertain = true (?)` | 开放式搜寻/排障（如翻未知历史归档），**仍正常渲染进度条与倒计时**，但自动拉宽预测区间并标 `置信度: 中/低` |
| `[~6t!+120s]` | `K_rem = 6`, `weight = heavy`, `toolWait = 120s` | 除 6 轮重思考外，还包含预计约 `120s` 的重型命令等待（如 `ffmpeg` 转码、大型编译、CAE 求解） |

#### （2）零侵入性保障
- **标题净化**：`Collector.cs` 在 `PreToolUse(update_focus)` 中匹配到尾标后，提取结构化字段存入 `state["agentHint"]`，并**把 `[~...]` 从展示用的 `focusTitle` 中剥离**，保持 UI 阶段文案干净。
- **阶段里程碑同步更新**：当 Agent 在第 3 轮发现新情况（例如主目录没找到脚本需扩大翻找 `[~9t?]`，或已找到脚本准备收尾 `[~1t]`）时，随该阶段原本的 `update_focus` 自然刷新 `K_rem`。
- **无标签平滑退化（Graceful Fallback）**：若某任务或子代理未输出尾标，引擎 100% 兼容退化至“`update_steps` 步骤加权 + 已执行回合速率外推”逻辑，绝不报错。

---

### 3.4 第三级（`t = 45s → 100%`）：Token 吞吐感知与防乐观校准动力学引擎

大模型对“还剩几轮”的判断远准于外部正则，但大模型普遍存在**系统性乐观偏差**（例如报 `[~3t]` 实际常跑 `4` 轮），且大模型不知道当前上下文体积对应的物理推理耗时。本地 C# 引擎通过以下 4 个数学组件将 $K_{\text{rem}}$ 转化为高精度秒数与平滑百分比：

#### （1）自动回合递减追踪（Turn Burn-Down）
设 Agent 在已完成回合数为 $I_{\text{anchor}}$ 时上报了 $K_{\text{anchor}}$。在随后的第 $I$ 回合（若 Agent 未重新上报新尾标），当前有效剩余回合数为：
$$K_{\text{eff}}(I) = \begin{cases} K_{\text{anchor}} - (I - I_{\text{anchor}}), & \text{当 } I - I_{\text{anchor}} < K_{\text{anchor}} \\ \max\left(0.6,\; 0.85 \cdot e^{-0.25 (I - I_{\text{anchor}} - K_{\text{anchor}})}\right), & \text{当超出原报轮数时平滑渐近} \end{cases}$$

#### （2）基于 `transcript.jsonl` 的单轮物理耗时估计（$\hat{\tau}_{\text{turn}}$）
每次 Hook 触发时，从 `transcript.jsonl` 增量读取本场最新已完成回合的实测耗时与 Token 规模，融合模型先验与本场实时轮速：
$$\hat{\tau}_{\text{turn}} = \alpha_n \cdot \bar{\tau}_{\text{session\_trimmed}} + (1 - \alpha_n) \cdot \Big(\tau_{\text{model\_ewma}} \cdot \phi(C_{\text{tok}}) \cdot \psi(\text{weightFlag})\Big)$$
其中：
- $\alpha_n = \frac{n_{\text{turns}}}{n_{\text{turns}} + 2}$（随着本场实测回合数 $n_{\text{turns}}$ 增加，迅速收敛到本场真实轮速——例如看 4K 视频帧本场前两轮实测 `135s/轮`，第 2 轮起即以本场实测主导）；
- $\phi(C_{\text{tok}}) = 1 + 0.35 \cdot \max\left(0, \ln\frac{C_{\text{tok}}}{35000}\right)$ 为长上下文物理膨胀系数；
- $\psi(\text{normal}) = 1.0,\; \psi(\text{heavy `!`}) = 1.75$（仅在冷启动 $n_{\text{turns}} < 2$ 时生效，避免与本场实测重度轮速重复相乘）。

#### （3）模型乐观偏差在线校准系数（$\beta_m$）
在 `Stop(completed)` 时，若本场曾记录过首轮早鸟上报 $(I_{\text{first}}, K_{\text{first}})$ 且最终总回合数为 $I_{\text{total}}$，则实际剩余轮数与上报轮数之比为 $r = \frac{\max(1, I_{\text{total}} - I_{\text{first}})}{K_{\text{first}}}$。通过 Winsorized EWMA（裁剪至 $[0.7, 2.4]$，学习率 $0.20$）按模型维护校准因子 $\beta_m \in [0.80, 1.95]$（初始值 `1.15`）：
$$\widehat{T}_{\text{rem}} = \beta_m \cdot K_{\text{eff}}(I) \cdot \hat{\tau}_{\text{turn}} + T_{\text{tool\_rem}}$$

#### （4）1Hz 连续进度条与防卡死 / 防误伤保护
1. **统一百分比融合公式**：
   - 无 `update_steps` 时：$P_{\text{raw}} = \frac{T_{\text{elapsed}}}{T_{\text{elapsed}} + \widehat{T}_{\text{rem}}} \times 100\%$；
   - 有 `update_steps` 时：将 Agent 尾标估算的 $\widehat{T}_{\text{rem, hint}}$ 与步骤速率缩放后的 $\widehat{T}_{\text{rem, steps}}$ 加权融合（$0.65 \cdot \widehat{T}_{\text{rem, hint}} + 0.35 \cdot \widehat{T}_{\text{rem, steps}}$），确保步骤进度与总时间一致。
2. **重尾流式防假收敛（保留并优化 `v0.5` 机制）**：
   - 当单次无 Hook LLM 思考流持续时间超过 $\hat{\tau}_{\text{turn}}$ 时，1Hz 服务端按 Lomax/Pareto 条件生存率动态上调该轮剩余时间，并在创作/写码任务首个产物落盘前将百分比渐近软封顶在 `68%`，杜绝“卡在 91% 永远剩 9 秒”。
3. **中途轮数上调时的“零回退缓行棘轮”（Zero-Rollback Glide）**：
   - 若中途发现隐藏复杂度，Agent 将尾标从 `[~3t]` 上调为 `[~8t]`，$\widehat{T}_{\text{rem}}$ 立即如实上调，而**进度条百分比保持在当前值缓行暂停（直到新的时间比例追平当前百分比后再继续递增）**，既不欺骗剩余时间，也不发生刺眼的进度条倒退。
4. **人工等待停表与目标时长正则收紧**：
   - `ask_question` 等待用户点选期间状态置为 `waiting_user`，冻结已耗时累加；
   - **彻底修复 `8.2 小时` 乌龙 Bug**：废弃从任意 `run_command` 参数或普通描述文本中盲目抓取时长作为 `explicitTargetSec` 的逻辑；仅当用户 Prompt 明确包含“持续压测/定时运行/跑满 + 时长”意图指令（或 `schedule` 工具设置了明确 `MaxIterations` 周期）时才启用目标时长锚定。

---

## 4. 代码文件改造清单

| 文件路径 | 核心改造内容 |
| :--- | :--- |
| `rules/AGENTS.md` | 精简为 2 条清晰规则：① 保持多步任务 `update_steps` 习惯；② 严禁在常规执行中调用 `eta_*` MCP 工具，仅在多步任务自然调用 `update_focus` 时在末尾附带 `[~Kt]` / `[~Kt!]` / `[~Kt?]` 微标签 |
| `src/collector/Collector.cs`<br>(`src/collector/collector.py` 同步) | ① 新增 `ReadTranscriptTailTelemetry()` 增量读取 `transcript.jsonl` 的 `ContextTokens` 与最新单轮吞吐耗时 + `.user_uploaded/` 媒体体积扫描；<br>② 新增 `ParseFocusMicroTag()` 解析并剥离 `[~Kt...]` 尾标，实现 $K_{\text{eff}}(I)$ 递减与 $\beta_m$ 在线乐观校准；<br>③ 收紧 `ParseExplicitTargetSeconds` 消除视频/日志数字误触发 8 小时 Bug；<br>④ 实现缓行防回退棘轮（进度扩容时持平缓行，不回退、不跨模式锁死 94%） |
| `src/server/EtaMcpServer.cs`<br>(`src/server/eta_mcp_server.py` 同步) | 升级 1Hz `InterpolateInFlightWallClock`：结合 $\hat{\tau}_{\text{turn}}$ 做单轮内实时倒数与超长流式重尾延展，支持 `waiting_user` 停表状态与多任务并发列表同步展示剩余轮数/时间 |
| `src/ui/app.html` | ① 始终保持顶部主进度条 `0% → 100%` 与精确剩余时间区间；<br>② 在副标题透明展示当前估算依据（如 `基于 AI 评估剩余 ~5 轮 × 本场实测 41s/轮` 或 `基于上下文物理体积冷启动预估`），完成后对比“首轮锁定预估 vs 实测耗时” |
| `scripts/test-v2-relay-engine.ps1` | 新增覆盖 4 类极端真实场景（30s 口语短问答、90s vs 15m SSH 分化、30m 视频多模态排障、中途扩容零回退、8.2h 误伤回归）的自动化测试套件 |

---

## 5. 四大真实场景端到端时刻推演表（验收标准）

| 场景 | `t = 0s`（按下回车第 1 秒） | `t = 20s ~ 45s`（首轮刚结束，前 5% 进度） | 中途执行期（1Hz 走表） | 完成收尾 |
| :--- | :--- | :--- | :--- | :--- |
| **1. 口语短问答 (`30s`)**<br>`"启动雷达录包命令是啥laizhe"` | 物理扫描无重媒体、短句 → 进度 `3%`，**预计剩余 `~32s–44s`** | `t=14s` 读完笔记不打尾标（0 Token），进度平滑走至 `42%`，剩余 `~18s` | `42% → 75% → 94%` 匀速倒数 | `t=30s` 变绿 `100%`（全程有准进度条） |
| **2. 简单 SSH (`90s`)**<br>`"192.168.1.113 帮我ssh他"` | 识别 SSH 连接请求 → 进度 `2%`，预计剩余 `~1m 20s–2m` | `t=24s` 连上主机拿到信息，无后续多轮（或标 `[~1t]`）→ **锁定总耗时 `~1m 25s`，剩余 `~1m`** | `28% → 65% → 92%` | `t=90s` `100%`（不再被一刀切高估成 4m20s） |
| **3. NUC 考古找旧脚本 (`14m52s`)**<br>`"连NUC找两个月前动捕脚本"` | 起步进度 `2%`，冷启动预估 `~2m–3.5m` | `t=40s` 主目录未命中、看到多个归档包，AI 报 `[~11t?]` → **在第 40 秒即锁定进度 `6%`、预计剩余 `~11m–15m`** | 每查完一处 $K_{\text{eff}}$ 递减；中途加查目录时百分比持平缓行不回退；找到脚本报 `[~1t]` 精准倒数最后 1 分钟 | `t=14m52s` `100%`（第 1 分钟内即给出十几分钟真实预期） |
| **4. 双 4K 视频 + 日志排障 (`30m29s`)**<br>`"结合两段起飞 MP4 分析柔性臂..."` | 扫描到 `.mp4` 视频路径 + 长上下文 → 起步预估 `~8m–14m` | `t=28s` AI 抽帧建 4 步计划并报 `[~12t!+150s]` → **第 28 秒即上调至 `进度 3% · 预计剩余 ~24m–31m`** | 读取 `transcript.jsonl` 测出多图单轮实测 `138s/轮`，1Hz 进度条稳定推进 30 分钟不卡 91% | `t=30m29s` `100%`（首轮锁定准确度 >85%） |

---

## 6. 请审阅 AI 重点评估与挑刺的 6 个问题

在正式编码实现前，请审阅 AI 针对以下潜在薄弱点给出尖锐意见与改进建议：

1. **微标签遵从率与注意力干扰（Compliance vs. Distraction）**：
   - 在 `rules/AGENTS.md` 中要求多步任务在 `update_focus` 末尾追加 `[~Kt]`，在实际长对话（上下文 >100k Token）或与其他强规则插件（如 CAD/Swarm）共存时，大模型的遵从率是否会衰减？提示词措辞应如何设计才能既高遵从又绝不诱发多余的 `update_focus` 调用？
2. **乐观校准系数 $\beta_m$ 的统计可辨识性与漂移问题**：
   - 不同类型任务（确定性写代码 vs 开放式 `[~Kt?]` 搜索）的轮数低估倍数分布显然不同：是否应该将 $\beta_m$ 拆分为 $\beta_{m, \text{certain}}$ 与 $\beta_{m, \text{uncertain}}$ 两个独立校准系数，还是用分位数回归处理 `[~Kt?]` 的右偏重尾？
3. **中途 `K_rem` 大幅上调时的进度条用户体验（Progress Bar UX under Upward Revision）**：
   - 当任务在 `40%` 处因发现深层 Bug 导致 `K_rem` 从 `[~2t]` 突增到 `[~8t]` 时，“保持 `40%` 持平缓行（Freeze-and-Glide）”与“按极慢正斜率微增（Creep at 0.1%/turn）”哪种对开发者心理预期更友好、更不产生“程序卡死了”的错觉？
4. **`transcript.jsonl` 高频增量读取的跨平台 I/O 安全性**：
   - Windows 下宿主进程正在写入 `transcript.jsonl` 时，`eta-collector.exe` 以 `FileShare.ReadWrite` 只读尾部 32KB 是否存在锁竞争或半行 JSON 截断边界情况？
5. **并发子代理（`invoke_subagent` / Background Commands）的轮数折算问题**：
   - 当主 Agent 派出 2 个并行 `subagent` 或后台长耗时脚本时，主 Agent 自身的 `invocationCount` 只增加 1~2 轮，但真实墙钟耗时由最慢的子代理决定。此时 `[~Kt + <ToolSec>s]` 是否足以覆盖子代理耗时，还是主会话应自动聚合活跃子会话的 `etaPointSec`？
6. **是否存在更优的数学模型或极简替代设计**：
   - 在上述宿主约束下，是否有我们尚未考虑到的更简洁或鲁棒的在线估计结构？
