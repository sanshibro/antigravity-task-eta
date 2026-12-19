param(
    [int]$DurationSeconds = 15,
    [int]$DurationMinutes = 0,
    [int]$PauseMsBetweenEvents = 60,
    [string]$ReportPath = ""
)

$ErrorActionPreference = "Stop"
[Console]::InputEncoding = [System.Text.UTF8Encoding]::new($false)
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
$OutputEncoding = [System.Text.UTF8Encoding]::new($false)

$repoRoot = Split-Path -Parent $PSScriptRoot
$collectorExe = Join-Path $repoRoot "bin\eta-collector.exe"
$mcpExe = Join-Path $repoRoot "bin\eta-mcp-server.exe"

& (Join-Path $repoRoot "scripts\build-windows.ps1")

$totalSeconds = if ($DurationMinutes -gt 0) { $DurationMinutes * 60 } else { $DurationSeconds }
if ([string]::IsNullOrWhiteSpace($ReportPath)) {
    $repDir = Join-Path $repoRoot "reports"
    New-Item -ItemType Directory -Force -Path $repDir | Out-Null
    $ReportPath = Join-Path $repDir "stress-test-latest.md"
}

$tempData = Join-Path $env:TEMP ("antigravity-eta-stress-" + [guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Force -Path $tempData | Out-Null
$env:PLUGIN_DATA = $tempData

$latenciesMs = New-Object System.Collections.Generic.List[double]
$jsonErrors = 0
$totalEvents = 0
$completedWorkflows = 0
$inlineBarsEmitted = 0
$mcpChecksPassed = 0
$mcpChecksFailed = 0
$continuityAssertionsPassed = 0
$continuityAssertionsTotal = 0
$targetAnchorAssertionsPassed = 0
$targetAnchorAssertionsTotal = 0

function Invoke-Collector([string]$jsonPayload) {
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $out = $jsonPayload | & $collectorExe
    $sw.Stop()
    $script:totalEvents++
    $script:latenciesMs.Add($sw.Elapsed.TotalMilliseconds)
    try {
        $parsed = $out | ConvertFrom-Json
        if ($parsed.injectSteps) { $script:inlineBarsEmitted++ }
        return $parsed
    }
    catch {
        $script:jsonErrors++
        return $null
    }
}

function Query-McpState([string]$convId) {
    $mcpReq = (@{
        jsonrpc = "2.0"
        id = 1
        method = "tools/call"
        params = @{ name = "eta_get_live_state"; arguments = @{ conversationId = $convId } }
    } | ConvertTo-Json -Depth 5 -Compress)
    $mcpOut = $mcpReq | & $mcpExe --data-dir $tempData --plugin-root $repoRoot
    return ($mcpOut | ConvertFrom-Json).result.structuredContent
}

function Run-DeterministicRegressionSuite() {
    $cid = "reg-mission-01"
    $prompt1 = "帮我设计一个小时左右的压测任务并边测边改"

    # 1. Start mission with explicit 1-hour prompt
    Invoke-Collector (@{ conversationId = $cid; hookEventName = "SessionStart"; modelName = "gemini-4-carbon-high"; lastUserInput = $prompt1 } | ConvertTo-Json -Compress) | Out-Null
    Invoke-Collector (@{ conversationId = $cid; hookEventName = "PreInvocation"; invocationNum = 0; modelName = "gemini-4-carbon-high"; lastUserInput = $prompt1 } | ConvertTo-Json -Compress) | Out-Null
    Start-Sleep -Milliseconds 40
    Invoke-Collector (@{ conversationId = $cid; hookEventName = "PostInvocation"; invocationNum = 0; modelName = "gemini-4-carbon-high"; lastUserInput = $prompt1 } | ConvertTo-Json -Compress) | Out-Null

    # Step 1 in_progress -> done, Step 2 in_progress
    $stepsA = @(
        @{ title = "初始化压测配置"; status = "in_progress" },
        @{ title = "启动后台长稳压测"; status = "pending" },
        @{ title = "汇总报告并推送"; status = "pending" }
    )
    Invoke-Collector (@{ conversationId = $cid; hookEventName = "PreToolUse"; modelName = "gemini-4-carbon-high"; toolCall = @{ id = "s1"; name = "update_steps"; args = @{ steps = $stepsA } } } | ConvertTo-Json -Depth 6 -Compress) | Out-Null
    Start-Sleep -Milliseconds 50
    Invoke-Collector (@{ conversationId = $cid; hookEventName = "PostToolUse"; modelName = "gemini-4-carbon-high"; toolCall = @{ id = "s1"; name = "update_steps"; args = @{ steps = $stepsA } } } | ConvertTo-Json -Depth 6 -Compress) | Out-Null

    $stepsB = @(
        @{ title = "初始化压测配置"; status = "done" },
        @{ title = "启动后台长稳压测"; status = "in_progress" },
        @{ title = "汇总报告并推送"; status = "pending" }
    )
    Invoke-Collector (@{ conversationId = $cid; hookEventName = "PreToolUse"; modelName = "gemini-4-carbon-high"; toolCall = @{ id = "s2"; name = "update_steps"; args = @{ steps = $stepsB } } } | ConvertTo-Json -Depth 6 -Compress) | Out-Null
    Invoke-Collector (@{ conversationId = $cid; hookEventName = "PreToolUse"; modelName = "gemini-4-carbon-high"; toolCall = @{ id = "c1"; name = "run_command"; args = @{ CommandLine = "stress-test.ps1 -DurationMinutes 60"; NotificationTimeoutSeconds = 3660 } } } | ConvertTo-Json -Depth 6 -Compress) | Out-Null
    Start-Sleep -Milliseconds 50
    Invoke-Collector (@{ conversationId = $cid; hookEventName = "PostToolUse"; modelName = "gemini-4-carbon-high"; toolCall = @{ id = "c1"; name = "run_command"; args = @{ CommandLine = "stress-test.ps1 -DurationMinutes 60"; NotificationTimeoutSeconds = 3660 } } } | ConvertTo-Json -Depth 6 -Compress) | Out-Null

    # Stop Turn 1 with background task active (fullyIdle = false)
    Invoke-Collector (@{ conversationId = $cid; hookEventName = "Stop"; fullyIdle = $false; terminationReason = "NO_TOOL_CALL"; modelName = "gemini-4-carbon-high" } | ConvertTo-Json -Compress) | Out-Null

    $stAfterStop = Query-McpState $cid
    $elapBeforeWake = [long]$stAfterStop.activeElapsedMs

    # Assert 1: Target anchor (~3600s) & Initial Baseline locked
    $script:targetAnchorAssertionsTotal++
    if ([int]$stAfterStop.explicitTargetSec -eq 3600 -and [int]$stAfterStop.eta.initialTotalMinSec -ge 3200 -and [int]$stAfterStop.eta.totalMinSec -ge 3300 -and $stAfterStop.status -eq "background_running") {
        $script:targetAnchorAssertionsPassed++
    }

    # Turn 2: Background wakeup (invocationNum = 0) -> MUST preserve activeElapsedMs, steps, and Step 1 durationMs!
    Start-Sleep -Milliseconds 60
    Invoke-Collector (@{ conversationId = $cid; hookEventName = "PreInvocation"; invocationNum = 0; modelName = "gemini-4-carbon-high"; lastUserInput = "" } | ConvertTo-Json -Compress) | Out-Null
    $stAfterWake = Query-McpState $cid

    $script:continuityAssertionsTotal++
    if ($stAfterWake.steps.Count -eq 3 -and [long]$stAfterWake.activeElapsedMs -gt $elapBeforeWake -and [long]$stAfterWake.steps[0].durationMs -gt 0) {
        $script:continuityAssertionsPassed++
    }

    # Complete remaining steps and Stop with fullyIdle = true
    $stepsDone = @(
        @{ title = "初始化压测配置"; status = "done" },
        @{ title = "启动后台长稳压测"; status = "done" },
        @{ title = "汇总报告并推送"; status = "done" }
    )
    Invoke-Collector (@{ conversationId = $cid; hookEventName = "PostToolUse"; modelName = "gemini-4-carbon-high"; toolCall = @{ id = "s3"; name = "update_steps"; args = @{ steps = $stepsDone } } } | ConvertTo-Json -Depth 6 -Compress) | Out-Null
    Invoke-Collector (@{ conversationId = $cid; hookEventName = "Stop"; fullyIdle = $true; terminationReason = "NO_TOOL_CALL"; modelName = "gemini-4-carbon-high" } | ConvertTo-Json -Compress) | Out-Null

    # Turn 3: Brand-new user prompt after completed & fullyIdle -> MUST cleanly reset mission!
    Invoke-Collector (@{ conversationId = $cid; hookEventName = "PreInvocation"; invocationNum = 0; modelName = "gemini-4-carbon-high"; lastUserInput = "现在开始一个全新的短任务：检查 README 格式" } | ConvertTo-Json -Compress) | Out-Null
    $stNewMission = Query-McpState $cid

    $script:continuityAssertionsTotal++
    if ($stNewMission.steps.Count -eq 0 -and [int]$stNewMission.explicitTargetSec -eq 0 -and [long]$stNewMission.activeElapsedMs -lt 500) {
        $script:continuityAssertionsPassed++
    }
}

function Write-RollingReport([double]$elapsedSec, [string]$statusText) {
    $sorted = @($script:latenciesMs | Sort-Object)
    $cnt = $sorted.Count
    $p50 = if ($cnt -gt 0) { [math]::Round($sorted[[int]($cnt * 0.50)], 1) } else { 0 }
    $p95 = if ($cnt -gt 0) { [math]::Round($sorted[[int][math]::Min($cnt - 1, $cnt * 0.95)], 1) } else { 0 }
    $p99 = if ($cnt -gt 0) { [math]::Round($sorted[[int][math]::Min($cnt - 1, $cnt * 0.99)], 1) } else { 0 }

    $nowStr = (Get-Date).ToString("yyyy-MM-dd HH:mm:ss")
    $md = @"
# Antigravity Task ETA Stress & Soak Test Report (v0.2 Mission-Level Total ETA)

- **Status**: $statusText
- **Updated**: $nowStr
- **Elapsed**: $([math]::Round($elapsedSec, 1))s / ${totalSeconds}s
- **Completed Multi-Turn Workflows**: $completedWorkflows
- **Total Hook Events Processed**: $totalEvents
- **Hook Latency (ms)**: P50 = **${p50}ms** | P95 = **${p95}ms** | P99 = **${p99}ms**
- **JSON Contract Errors**: $jsonErrors
- **Hierarchical Zero-Token Progress Bars Emitted**: $inlineBarsEmitted
- **Cross-Turn Wakeup Continuity & Clean Reset Assertions**: $continuityAssertionsPassed / $continuityAssertionsTotal passed
- **Explicit Long-Task Target & Initial Baseline Assertions**: $targetAnchorAssertionsPassed / $targetAnchorAssertionsTotal passed
- **MCP Server Live State & Total ETA Checks**: $mcpChecksPassed passed / $mcpChecksFailed failed
"@
    [System.IO.File]::WriteAllText($ReportPath, $md, (New-Object System.Text.UTF8Encoding($false)))
}

try {
    Run-DeterministicRegressionSuite

    $scenarios = @(
        @{
            name = "1h Soak Mission With Background Wakeups"
            prompt = "执行 30 分钟跨插件联调任务"
            model = "gemini-4-carbon-high"
            steps = @("调研 CAD 装配与接口规范", "编写控制器与前端代码", "执行 FEA 仿真与单元测试", "打包部署到 Netlify")
            tools = @("read_file", "edit_file", "mcp_cad_cad_calculix_gmsh_run_fea", "mcp_netlify_deploy_services_updater")
        },
        @{
            name = "Standard Multi-Step Refactor + Retry"
            prompt = "重构数据库迁移模块并跑通测试"
            model = "gemini-4-neon-medium"
            steps = @("分析数据库表结构", "编写 Supabase 迁移脚本", "执行构建与迁移验证", "推送发布上线")
            tools = @("search_web", "write_file", "run_command", "mcp_supabase_apply_migration")
        }
    )

    $runSw = [System.Diagnostics.Stopwatch]::StartNew()
    $lastReportSec = -60.0
    $wfIdx = 0

    while ($runSw.Elapsed.TotalSeconds -lt $totalSeconds) {
        $wfIdx++
        $sc = $scenarios[$wfIdx % $scenarios.Count]
        $convId = "stress-conv-" + ($wfIdx % 4)
        $model = $sc.model

        Invoke-Collector (@{ conversationId = $convId; hookEventName = "SessionStart"; modelName = $model; lastUserInput = $sc.prompt } | ConvertTo-Json -Compress) | Out-Null

        for ($s = 0; $s -lt $sc.steps.Count; $s++) {
            if ($runSw.Elapsed.TotalSeconds -ge $totalSeconds) { break }

            # Simulate background stop + wakeup between step 1 and step 2!
            if ($s -eq 2) {
                Invoke-Collector (@{ conversationId = $convId; hookEventName = "Stop"; fullyIdle = $false; terminationReason = "NO_TOOL_CALL"; modelName = $model } | ConvertTo-Json -Compress) | Out-Null
                Start-Sleep -Milliseconds $PauseMsBetweenEvents
                Invoke-Collector (@{ conversationId = $convId; hookEventName = "PreInvocation"; invocationNum = 0; modelName = $model; lastUserInput = "" } | ConvertTo-Json -Compress) | Out-Null
            }
            else {
                Invoke-Collector (@{ conversationId = $convId; hookEventName = "PreInvocation"; invocationNum = ($s + 1); modelName = $model; lastUserInput = $sc.prompt } | ConvertTo-Json -Compress) | Out-Null
            }

            Start-Sleep -Milliseconds $PauseMsBetweenEvents
            Invoke-Collector (@{ conversationId = $convId; hookEventName = "PostInvocation"; invocationNum = ($s + 1); modelName = $model } | ConvertTo-Json -Compress) | Out-Null

            $stepList = @()
            for ($k = 0; $k -lt $sc.steps.Count; $k++) {
                $st = if ($k -lt $s) { "done" } elseif ($k -eq $s) { "in_progress" } else { "pending" }
                $stepList += @{ title = $sc.steps[$k]; status = $st }
            }

            Invoke-Collector (@{
                conversationId = $convId
                hookEventName = "PreToolUse"
                modelName = $model
                toolCall = @{ id = "u-$wfIdx-$s"; name = "update_steps"; args = @{ steps = $stepList } }
            } | ConvertTo-Json -Depth 6 -Compress) | Out-Null

            $toolName = $sc.tools[$s]
            $isErr = (($wfIdx % 3) -eq 0 -and $s -eq 2)
            Invoke-Collector (@{
                conversationId = $convId
                hookEventName = "PreToolUse"
                modelName = $model
                toolCall = @{ id = "t-$wfIdx-$s"; name = $toolName; args = @{ CommandLine = "npm test" } }
            } | ConvertTo-Json -Depth 5 -Compress) | Out-Null
            Start-Sleep -Milliseconds $PauseMsBetweenEvents

            $postToolObj = @{
                conversationId = $convId
                hookEventName = "PostToolUse"
                modelName = $model
                toolCall = @{ id = "t-$wfIdx-$s"; name = $toolName; args = @{ CommandLine = "npm test" } }
            }
            if ($isErr) { $postToolObj["error"] = "exit status 1" }
            Invoke-Collector ($postToolObj | ConvertTo-Json -Depth 5 -Compress) | Out-Null
        }

        try {
            $stCheck = Query-McpState $convId
            if ($stCheck -and $stCheck.eta -and $stCheck.eta.initialTotalMinSec -gt 0 -and $stCheck.eta.totalMinSec -gt 0 -and $stCheck.steps.Count -eq 4) {
                $mcpChecksPassed++
            }
            else {
                $mcpChecksFailed++
            }
        }
        catch {
            $mcpChecksFailed++
        }

        $doneAll = @()
        foreach ($title in $sc.steps) { $doneAll += @{ title = $title; status = "done" } }
        Invoke-Collector (@{
            conversationId = $convId
            hookEventName = "PostToolUse"
            modelName = $model
            toolCall = @{ id = "u-done-$wfIdx"; name = "update_steps"; args = @{ steps = $doneAll } }
        } | ConvertTo-Json -Depth 6 -Compress) | Out-Null

        Invoke-Collector (@{ conversationId = $convId; hookEventName = "Stop"; fullyIdle = $true; terminationReason = "NO_TOOL_CALL"; modelName = $model } | ConvertTo-Json -Compress) | Out-Null
        $completedWorkflows++

        if (($runSw.Elapsed.TotalSeconds - $lastReportSec) -ge 15.0) {
            $lastReportSec = $runSw.Elapsed.TotalSeconds
            Write-RollingReport $runSw.Elapsed.TotalSeconds "RUNNING"
        }
    }

    Write-RollingReport $runSw.Elapsed.TotalSeconds "COMPLETED"
    Get-Content $ReportPath -Encoding UTF8
}
finally {
    Remove-Item -Recurse -Force $tempData -ErrorAction SilentlyContinue
}
