# Antigravity 主流插件生态调研与无缝对接规范

为了让 `antigravity-task-eta` 在真实开发者的多插件环境中做到**“装上即协同、零冲突、零抢占”**，我们对 Google Antigravity 官方插件市场（Agent Marketplace）及 GitHub 开源生态（含从 Gemini CLI Extensions 与 Claude Code Plugins 迁移的插件体系）进行了系统梳理，并制定了四层无缝对接协议。

---

## 一、Antigravity 主流插件生态分类画像

根据 Antigravity 插件架构，主流插件主要通过 **MCP Server（`mcp_config.json`）**、**Skills（`SKILL.md`）**、**Rules（`rules/AGENTS.md`）**、**Hooks（`hooks.json`）** 与 **UI Sidecar / MCP App（`aux_pane`）** 五类原语扩展能力：

### 1. 云部署与全栈基础设施类
- **代表插件**：**Netlify**、**Vercel**、**Cloudflare**、**Railway**、**Google Cloud Developer**
- **耗时特征**：呈现强烈双峰分布——配置/日志读取工具通常在 `2s ~ 5s` 完成，而生产部署、边缘构建或远程 Agent Runner（如 `netlify-agent-runner`）往往耗时 `30s ~ 120s`。
- **对接策略**：在 `profiles/plugin-priors.json` 中按 `mcp_netlify_*`、`mcp_vercel_*`、`mcp_cloudflare_*` 建立双层先验（默认查询先验 + `deploy` / `agent-runner` 重负载模式匹配），并在执行期动态记录真实部署耗时。

### 2. 工业软件、CAD/ECAD 与科学仿真类
- **代表插件**：**CAD & Simulation (GemCAD)**、**Robotics Hardware Design**、**Scientific Literature**
- **耗时特征 & 特殊约束**：
  - 包含重度本地/远程求解器调用（如 CalculiX / SolidWorks / ANSYS FEA、Ngspice 仿真、Blender 渲染），单次工具调用可达 `20s ~ 180s`。
  - 强依赖侧边栏交互视口（如 `gemcad_viewer_open` 在 `aux_pane` 挂载实时 3D WebGL 视口），且拥有严格的 `AGENTS.md` 安全规则。
- **对接策略**：
  - **绝不自动抢占 `aux_pane`**：本插件默认采用对话流零 Token `user_markdown` 渲染里程碑进度条；`open_task_eta` 仅在用户主动点击侧边栏 `+` 菜单或明确要求打开面板时挂载，确保 3D CAD 视口不被顶掉。
  - **求解器专项识别**：针对包含 `fea`、`render`、`simulation` 的 MCP 工具自动套用长耗时先验。

### 3. 数据库与后端服务类
- **代表插件**：**Supabase**、**PlanetScale**、**Stripe**、**Clerk**
- **耗时特征**：SQL 查询与文档检索较快（`1.5s ~ 4s`），数据库分支创建（Branching）与迁移（Migrations）较慢（`10s ~ 35s`），且迁移失败常伴随 `1 ~ 2` 轮 SQL 修复重试。
- **对接策略**：捕获 `PostToolUse` 的 `error` 字段自动激活重试补偿模型，实时将进度条切换为琥珀色重试警示态并上调 $P_{80}$ 预计上限。

### 4. 浏览器调试与前端工程类
- **代表插件**：**Chrome DevTools**（Puppeteer / 性能追踪）、**Figma**、**Canva**、内置 `browser` 子代理
- **耗时特征**：单步 DOM 操作快，但整套 UI 走查、性能 Trace 录制或跨页面交互属于多步长链路任务。
- **对接策略**：同时监控 `mcp_chrome-devtools*` 与 `invoke_subagent`，将其纳入独立的 `Subagents & Workflows` 与 `Plugin: chrome-devtools` 耗时分桶。

### 5. 开发者文档检索、知识库与工作流编排类
- **代表插件**：**Context7**、**Google Developer Knowledge**、**Algolia DocSearch**、**Obsidian**、**Linear**、**Notion**、**Zapier**、**n8n**、**Harness**
- **耗时特征**：Context7 / Obsidian 属于高频低延迟上下文增强工具（`1s ~ 3s`）；Harness / n8n 属于外部流水线触发器。
- **对接策略**：在进度面板的 **Plugin & Tool Telemetry** 堆叠进度条中按插件名独立展示耗时占比，帮助开发者一眼看清时间花在“查文档”、“写代码”还是“等流水线”。

---

## 二、四层无缝对接技术协议（Zero-Conflict Protocol）

### 协议 1：非侵入式 Hook 链式共存（Hook Chaining Safety）
Antigravity 会将所有已启用插件的 `hooks.json` 按顺序合并执行。为保证与任何第三方安全拦截/格式化 Hook 100% 兼容：
1. `PreToolUse` 永远只做只读计时，固定返回 `{"decision":"allow"}`，**绝不输出 `overwrite` 字段**，不篡改任何工具入参，也不干扰组织级安全 Hook 的 `deny`/`ask` 裁决。
2. `PostToolUse` 永远固定返回 `{}`，**绝不输出 `overwriteResult` 字段**，确保其他插件的脱敏或后处理结果完整保留。
3. `PreInvocation` 注入进度条时严格保持 `systemMessage: ""`，仅填充 `metadata.user_markdown`，既满足 strict `protojson` 校验，又不会与任何插件的 System Prompt / Rules 产生语义干扰。

### 协议 2：自动命名空间学习（`<plugin>_<server>_<tool>` Auto-Discovery）
Antigravity 中所有插件提供的 MCP 工具在运行时均带有规范前缀（`mcp_<plugin>_<server>_<tool>`）。
- 即使安装了未收录进 `plugin-priors.json` 的全新社区开源插件（包括通过 `agy plugin install` 导入的 Gemini CLI 或 Claude Code 生态插件），采集器也会自动提取 `<plugin>` 命名空间创建独立的 EWMA 学习桶与 UI 图例，无需硬编码适配。

### 协议 3：开放子进度桥接协议（Open Sub-Step Progress Bridge）
对于执行超长批处理任务的第三方插件、自定义 Skill 或构建脚本，支持两种零耦合方式把内部精确进度注入本插件的进度条：

1. **MCP 工具调用方式**：
   调用 `eta_report_progress(percent=65, label="正在执行多网格 FEA 求解 (13/20)")`。
2. **共享状态文件方式（零 RPC 开销）**：
   直接向 `${PLUGIN_DATA}/external_progress/<conversationId>.json` 写入：
   ```json
   {
     "percent": 65,
     "label": "正在编译子模块 (13/20)",
     "updatedAtMs": 1797691800000
   }
   ```
   采集器与 MCP App 面板会自动读取并融合该子进度，同时将估算置信度提升至 `medium`/`high`。

### 协议 4：跨生态清单规范对齐
- 严格遵循原生 Antigravity 插件规范，将 `hooks.json` 直接置于插件根目录（`<plugin_root>/hooks.json`），且 `plugin.json` 仅使用官方白名单顶级字段，支持 `agy plugin validate` 与一键分发。
