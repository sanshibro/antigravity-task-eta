<p align="center">
  <img src="assets/logo.svg" width="96" height="96" alt="Task ETA Logo" />
</p>

<h1 align="center">antigravity-task-eta</h1>

<p align="center">
  <strong>Google Antigravity 实时任务进度条与动态剩余时间（ETA）估算插件</strong><br/>
  零 Token 对话流进度条 · 交互式 MCP App 侧边栏看板 · 跨插件无感协同与在线自校准
</p>

---

## ✨ 核心特性

1. **双形态进度条展现（Dual-Mode Progress Bars）**
   - **对话内嵌零 Token 里程碑进度条**：基于 `PreInvocation` 生命周期钩子的 `metadata.user_markdown` 机制，仅在任务步骤跨越里程碑时向用户 UI 渲染单行进度条（`systemMessage: ""`，**0 Token 消耗、不干扰模型上下文、不抢占侧边栏**）：
     > ⏳ **任务进度** `██████████░░░░░░` **62%** (3/4 · 执行编译与集成测试) · 已耗时 **1m 12s** · 预计剩余 **~45s – 1m 20s** *(置信度: 高)*
   - **交互式 MCP App 实时进度条看板（SEP-1865）**：提供流光动态主进度条、$P_{50} \sim P_{80}$ 剩余时间区间胶囊、分步瀑布流进度列表，以及**跨插件与工具耗时堆叠热力条**。

2. **三层渐进式 ETA 估算引擎（3-Tier Progressive Estimation）**
   - **Tier 1（结构化步骤加权预测）**：自动拦截 `update_steps`，按步骤语义（`调研` / `编码` / `构建测试` / `部署发布`）匹配不同先验耗时，并结合当前会话速度系数 $v_{\text{session}}$ 与报错重试惩罚动态修正。
   - **Tier 2（无步骤清单时的轨迹生存分析）**：当短任务或自由探索未声明 `update_steps` 时，基于最近工具调用状态机与同模型历史轮次分布进行条件剩余时间估算。
   - **Tier 3（EWMA 在线自学习与外部子进度桥接）**：每次工具或插件调用完成后通过指数加权移动平均（$\alpha = 0.3$）持续校准本机真实耗时，越用越准；并自动剔除 $>120\text{s}$ 的人工权限确认等待间隔。

3. **与主流 Antigravity 插件无缝对接（Zero-Conflict Interoperability）**
   - **纯旁路零侵入 Hook**：绝不改写 `PreToolUse.overwrite` 或 `PostToolUse.overwriteResult`，与安全审计、云部署拦截、CAD 规则等插件 `hooks.json` 顺序链式共存。
   - **自动识别 `<plugin>_<server>_<tool>` 命名空间**：内置主流插件（GemCAD、Netlify、Vercel、Cloudflare、Supabase、Chrome DevTools、Context7、Linear、Notion、Obsidian、Harness 等）的基准耗时画像，并对任意新装插件自动按前缀分桶学习。
   - **侧边栏友好礼让（`aux_pane` Coexistence）**：默认不强行弹窗抢占侧边栏，避免顶掉 GemCAD `CAD Viewport`、浏览器预览或文件对比视图；用户可随时从侧边栏 `+` 菜单或左侧全局栏按需固定打开。
   - **开放子进度上报协议**：提供 `eta_report_progress` 工具与 `${PLUGIN_DATA}/external_progress/<conversationId>.json` 文件协议，供第三方插件或长耗时构建脚本推送 `0% ~ 100%` 精确子进度。

---

## 🏗️ 系统架构

```mermaid
flowchart LR
  subgraph AGY["Antigravity Runtime"]
    Loop["Agent Execution Loop"]
    ChatUI["Chat Stream (Zero-Token user_markdown)"]
    PaneUI["Side Pane / Inline MCP App (ui://task-eta/app.html)"]
  end

  subgraph Plugin["task-eta Plugin"]
    Hooks["hooks.json<br/>(6 Lifecycle Events)"]
    Collector["Native / Python Collector<br/>(<15ms non-blocking)"]
    Store[("${PLUGIN_DATA}<br/>state/*.json + history/ewma.json")]
    McpSrv["eta-mcp-server<br/>(Stdio JSON-RPC)"]
    Priors["profiles/plugin-priors.json"]
  end

  subgraph Ecosystem["Other Installed Plugins"]
    OtherMCP["GemCAD / Netlify / Supabase /<br/>Chrome DevTools / Context7 ..."]
  end

  Loop -->|"stdin protojson"| Hooks --> Collector
  OtherMCP -.->|"mcp_<plugin>_* tool calls"| Loop
  Priors --> Collector
  Collector -->|"atomic write"| Store
  Collector -->|"milestone user_markdown"| ChatUI
  Store --> McpSrv
  McpSrv <-->|"SEP-1865 postMessage (2s poll)"| PaneUI
```

---

## 🔍 GitHub 同类开源项目调研与对比

在设计本插件前，我们调研了 GitHub 上 AI Coding Agent 进度条与耗时估算方向的代表性项目：

| 开源项目 / 规范 | 目标平台 | 核心机制 | 优势 | 局限性（本项目的改进点） |
| :--- | :--- | :--- | :--- | :--- |
| [`csinva/agent-progress`](https://github.com/csinva/agent-progress) | Claude Code | 长脚本运行超 1 分钟后调用一次 LLM 预估 ETA 并生成独立监控脚本刷新终端 statusline | 针对单条长脚本（训练/测试）有 `tqdm` 风格进度条且后续不烧 Token | 仅覆盖长耗时终端脚本，不感知多步 Agent 规划、跨插件工具调用与模型推理耗时 |
| [`sirmalloc/ccstatusline`](https://github.com/sirmalloc/ccstatusline) / [`Owloops/claude-powerline`](https://github.com/Owloops/claude-powerline) | Claude Code CLI | 读取 CLI 状态管道渲染上下文窗口占用进度条、费用与 Git 分支 | 极轻量、终端视觉直观 | 展示的是 **Token / 预算进度条** 而非 **任务剩余时间（ETA）** |
| **MCP `notifications/progress`** | 通用 MCP 客户端 | 工具执行时携带 `progressToken` 推送 `progress / total` | 单工具内部进度精确 | 只能反映单个 MCP 工具进度，无法衡量整场多轮 Agent 任务的剩余时间 |
| **`antigravity-task-eta`（本项目）** | **Google Antigravity** | **全生命周期 Hooks + `update_steps` 语义加权 + 跨插件 EWMA 画像 + 双形态进度条 UI** | 覆盖“模型推理 + 内置工具 + 第三方插件 + 子进度桥接”全链路，0 Token 内联展示 + 交互式侧边栏 | 针对 Antigravity 插件规范深度定制 |

---

## 🤝 主流 Antigravity 插件无缝对接矩阵

详细对接规范请参阅 [docs/PLUGIN_ECOSYSTEM_INTEGRATION.md](docs/PLUGIN_ECOSYSTEM_INTEGRATION.md)。

| 插件生态类别 | 代表插件 | 对接与协同策略 |
| :--- | :--- | :--- |
| **工业 CAD / CAE 仿真** | **CAD & Simulation (GemCAD)**、Robotics Hardware Design | 识别 `mcp_cad_cad_*` 重负载求解器（FEA/CFD/SPICE/渲染）长耗时先验；礼让 `aux_pane` 绝不顶掉 `CAD Viewport` |
| **云部署与 Serverless** | **Netlify**、**Vercel**、**Cloudflare**、**Railway**、**Google Cloud** | 区分元数据查询（秒级）与构建部署/远程 Agent Runner（分钟级）耗时分桶 |
| **数据库与后端** | **Supabase**、PlanetScale | 单独追踪 Schema Migration 与分支创建耗时，失败报错自动触发重试修正因子 |
| **浏览器与自动化测试** | **Chrome DevTools**、内置 `browser` Subagent | 追踪页面导航、性能录制与子代理异步周期 |
| **文档检索与知识库** | **Context7**、**Obsidian**、**Notion**、**Linear** | 归入高频低延迟检索分桶，在耗时热力条中独立统计上下文获取占比 |
| **CI/CD 与自动化流** | **Harness**、**Zapier**、**n8n** | 支持通过 `eta_report_progress` 实时回传流水线阶段百分比 |

---

## 🚀 快速安装与使用

### 方式一：通过 Antigravity CLI 一键安装
```bash
agy plugin install https://github.com/sanshibro/antigravity-task-eta
```

### 方式二：本地开发挂载
将本仓库克隆或软链接至全局插件目录 `~/.gemini/config/plugins/task-eta`（Windows 为 `%USERPROFILE%\.gemini\config\plugins\task-eta`）或项目级 `.agents/plugins/task-eta`：

- **Windows 零依赖自动编译**：首次触发时自动调用系统内置 `.NET Framework csc.exe` 编译原生 `bin\eta-collector.exe` 与 `bin\eta-mcp-server.exe`（无须预先安装 Python 或 Node.js，单次 Hook 执行 `<20ms`）。
- **macOS / Linux**：自动使用系统 `python3` 运行零第三方依赖的 `src/collector/collector.py` 与 `src/server/eta_mcp_server.py`。

### 手动编译与本地冒烟测试（Windows PowerShell）
```powershell
.\scripts\build-windows.ps1
.\scripts\test-smoke.ps1
```

---

## 📂 目录结构

```text
antigravity-task-eta/
├── plugin.json                         # Antigravity 插件标准清单
├── hooks.json                          # 6 大生命周期事件采集配置（位于插件根目录）
├── mcp_config.json                     # 本地 Stdio MCP Server 与 MCP App 注册
├── eta-collector / eta-collector.cmd   # 跨平台极速 Hook 启动器
├── eta-mcp-server / eta-mcp-server.cmd # 跨平台 MCP Server 启动器
├── assets/logo.svg                     # 适配深浅色主题的方形矢量图标
├── profiles/plugin-priors.json         # 内置工具与主流插件耗时先验表
├── rules/AGENTS.md                     # 轻量级多步任务步骤锚定规则
├── skills/task-eta/SKILL.md            # 按需激活的进度看板与校准技能
├── src/
│   ├── collector/                      # C# 原生采集器 + Python 跨平台采集器
│   ├── server/                         # C# 原生 MCP 服务 + Python 跨平台 MCP 服务
│   └── ui/app.html                     # 单文件零外部依赖 MCP App 进度条面板
├── scripts/                            # 编译与端到端冒烟测试脚本
└── docs/
    ├── DEVELOPMENT_PLAN.md             # 完整架构与算法开发方案
    └── PLUGIN_ECOSYSTEM_INTEGRATION.md # Antigravity 主流插件生态调研与对接规范
```

---

## 📄 开源协议

本项目基于 [MIT License](LICENSE) 开源。欢迎提交 Issue 与 PR 扩展更多插件耗时画像！
