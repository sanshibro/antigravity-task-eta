# 真实对话时间 vs 插件显示时间 校准迭代报告

## Round-1-Baseline-Check (2026-12-20 01:55:34)
- **真实对话挂钟已耗时**: **224.97s**
- **插件实时面板显示已耗时**: **225s**（挂钟漂移：**0.03s**）
- **内部子项累计**: LLM 思考 **219.94s** + 工具执行 **2.05s**（合计 **221.99s**）
- **初始基线总预估**: ~88s - 191s（来源：steps）
- **实时修正总耗时**: ~561s - 979s | **当前显示剩余**: ~336s - 754s
- **已完成步骤 EWMA 快照**: `{"tool:read_file":0.083,"cmd:get-childitem":0.246,"model:gemini-4-carbon-high":27.212,"turn_total:gemini-4-carbon-high":54.084,"tool:edit_file":0.084,"cmd:powershell":29.181,"tool:write_file":0.083,"cmd:set-location":1.582,"tool:manage_task":0.088,"tool:update_steps":0.083,"tool:update_focus":0.081,"model:gemini-4-neon-medium":23.867,"turn_total:gemini-4-neon-medium":71.241,"tool:call_mcp_tool":0.083,"tool:search_web":3.98,"tool:search_marketplace":0.672,"cmd:$inet":0.269,"cmd:$ewmafile":0.622,"cat:default":192.744}`

## Round-1-After-Model-And-Winsorized-Calibration (2026-12-20 01:57:03)
- **真实对话挂钟已耗时**: **313.71s**
- **插件实时面板显示已耗时**: **314s**（挂钟漂移：**0.29s**）
- **内部子项累计**: LLM 思考 **304.12s** + 工具执行 **5.84s**（合计 **309.96s**）
- **初始基线总预估**: ~88s - 191s（来源：steps）
- **实时修正总耗时**: ~575s - 1024s | **当前显示剩余**: ~261s - 710s
- **已完成步骤 EWMA 快照**: `{"tool:read_file":0.083,"cmd:get-childitem":0.246,"model:gemini-4-carbon-high":32.85,"turn_total:gemini-4-carbon-high":54.084,"tool:edit_file":0.085,"cmd:powershell":21.536,"tool:write_file":0.083,"cmd:set-location":1.582,"tool:manage_task":0.088,"tool:update_steps":0.083,"tool:update_focus":0.081,"model:gemini-4-neon-medium":23.867,"turn_total:gemini-4-neon-medium":71.241,"tool:call_mcp_tool":0.083,"tool:search_web":3.98,"tool:search_marketplace":0.672,"cmd:$inet":0.269,"cmd:$ewmafile":0.622}`

## Round-2-Real-Error-And-Wakeup-Check (2026-12-20 02:11:21)
- **真实对话挂钟已耗时**: **1171.88s**
- **插件实时面板显示已耗时**: **353s**（挂钟漂移：**-818.88s**）
- **内部子项累计**: LLM 思考 **335.44s** + 工具执行 **13.41s**（合计 **348.85s**）
- **初始基线总预估**: ~2484s - 3024s（来源：explicit_target）
- **实时修正总耗时**: ~2559s - 3097s | **当前显示剩余**: ~2206s - 2744s
- **已完成步骤 EWMA 快照**: `{"tool:read_file":0.083,"cmd:get-childitem":0.246,"model:gemini-4-carbon-high":24.301,"turn_total:gemini-4-carbon-high":54.084,"tool:edit_file":0.085,"cmd:powershell":21.536,"tool:write_file":0.083,"cmd:set-location":1.582,"tool:manage_task":0.088,"tool:update_steps":0.086,"tool:update_focus":0.082,"model:gemini-4-neon-medium":23.867,"turn_total:gemini-4-neon-medium":71.241,"tool:call_mcp_tool":0.083,"tool:search_web":3.98,"tool:search_marketplace":0.672,"cmd:$inet":0.269,"cmd:$ewmafile":2.606}`

## Round-2-After-Schedule-WallClock-Fix (2026-12-20 02:12:32)
- **真实对话挂钟已耗时**: **1242.78s**
- **插件实时面板显示已耗时**: **1243s**（挂钟漂移：**0.22s**）
- **内部子项累计**: LLM 思考 **401.32s** + 工具执行 **17.44s**（合计 **418.76s**）
- **初始基线总预估**: ~2484s - 3024s（来源：explicit_target）
- **实时修正总耗时**: ~2563s - 3042s | **当前显示剩余**: ~1320s - 1799s
- **已完成步骤 EWMA 快照**: `{"tool:read_file":0.083,"cmd:get-childitem":0.246,"model:gemini-4-carbon-high":27.307,"turn_total:gemini-4-carbon-high":54.084,"tool:edit_file":0.085,"cmd:powershell":16.182,"tool:write_file":0.083,"cmd:set-location":1.582,"tool:manage_task":0.088,"tool:update_steps":0.086,"tool:update_focus":0.082,"model:gemini-4-neon-medium":23.867,"turn_total:gemini-4-neon-medium":71.241,"tool:call_mcp_tool":0.083,"tool:search_web":3.98,"tool:search_marketplace":0.672,"cmd:$inet":0.269,"cmd:$ewmafile":2.606}`

## Round-3-Real-Parallel-Tools-And-Wakeup (2026-12-20 02:26:18)
- **真实对话挂钟已耗时**: **2069.02s**
- **插件实时面板显示已耗时**: **2069s**（挂钟漂移：**-0.02s**）
- **内部子项累计**: LLM 思考 **429.89s** + 工具执行 **24.91s**（合计 **454.8s**）
- **初始基线总预估**: ~2484s - 3024s（来源：explicit_target）
- **实时修正总耗时**: ~2662s - 2796s | **当前显示剩余**: ~593s - 727s
- **已完成步骤 EWMA 快照**: `{"tool:read_file":0.084,"cmd:get-childitem":0.246,"model:gemini-4-carbon-high":20.734,"turn_total:gemini-4-carbon-high":54.084,"tool:edit_file":0.085,"cmd:powershell":13.466,"tool:write_file":0.083,"cmd:set-location":1.582,"tool:manage_task":0.088,"tool:update_steps":0.086,"tool:update_focus":0.082,"model:gemini-4-neon-medium":23.867,"turn_total:gemini-4-neon-medium":71.241,"tool:call_mcp_tool":0.084,"tool:search_web":3.98,"tool:search_marketplace":0.672,"cmd:$inet":0.269,"cmd:$ewmafile":2.606,"cat:verification":65.28}`

## Round-4-Final-50Min-Convergence-Check (2026-12-20 02:41:15)
- **真实对话挂钟已耗时**: **2965.82s**
- **插件实时面板显示已耗时**: **2966s**（挂钟漂移：**0.18s**）
- **内部子项累计**: LLM 思考 **483.72s** + 工具执行 **2665.48s**（合计 **3149.2s**）
- **初始基线总预估**: ~2484s - 3024s（来源：explicit_target）
- **实时修正总耗时**: ~3018s - 3058s | **当前显示剩余**: ~52s - 92s
- **已完成步骤 EWMA 快照**: `{"tool:read_file":0.084,"cmd:get-childitem":0.246,"model:gemini-4-carbon-high":17.595,"turn_total:gemini-4-carbon-high":54.084,"tool:edit_file":0.086,"cmd:powershell":8.634,"tool:write_file":0.083,"cmd:set-location":1.582,"tool:manage_task":0.088,"tool:update_steps":0.086,"tool:update_focus":0.082,"model:gemini-4-neon-medium":23.867,"turn_total:gemini-4-neon-medium":71.241,"tool:call_mcp_tool":0.084,"tool:search_web":3.98,"tool:search_marketplace":0.672,"cmd:$inet":0.269,"cmd:$ewmafile":2.606,"cat:verification":65.28,"tool:schedule":2632.423}`
