param(
    [int]$DurationSeconds = 20,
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

if (-not (Test-Path $collectorExe) -or -not (Test-Path $mcpExe)) {
    & (Join-Path $repoRoot "scripts\build-windows.ps1")
}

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
$stepAttributionChecks = 0
$stepAttributionPassed = 0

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

function Write-RollingReport([double]$elapsedSec, [string]$statusText) {
    $sorted = @($script:latenciesMs | Sort-Object)
    $cnt = $sorted.Count
    $p50 = if ($cnt -gt 0) { [math]::Round($sorted[[int]($cnt * 0.50)], 1) } else { 0 }
    $p95 = if ($cnt -gt 0) { [math]::Round($sorted[[int][math]::Min($cnt - 1, $cnt * 0.95)], 1) } else { 0 }
    $p99 = if ($cnt -gt 0) { [math]::Round($sorted[[int][math]::Min($cnt - 1, $cnt * 0.99)], 1) } else { 0 }

    $nowStr = (Get-Date).ToString("yyyy-MM-dd HH:mm:ss")
    $md = @"
# Antigravity Task ETA Stress & Soak Test Report

- **Status**: $statusText
- **Updated**: $nowStr
- **Elapsed**: $([math]::Round($elapsedSec, 1))s / ${totalSeconds}s
- **Completed Simulated Multi-Step Workflows**: $completedWorkflows
- **Total Hook Events Processed**: $totalEvents
- **Hook Latency (ms)**: P50 = **${p50}ms** | P95 = **${p95}ms** | P99 = **${p99}ms**
- **JSON Contract Errors**: $jsonErrors
- **Zero-Token Inline Progress Bars Emitted**: $inlineBarsEmitted
- **MCP Server Live State Checks**: $mcpChecksPassed passed / $mcpChecksFailed failed
- **Per-Step Phase Attribution Checks**: $stepAttributionPassed / $stepAttributionChecks passed
"@
    [System.IO.File]::WriteAllText($ReportPath, $md, (New-Object System.Text.UTF8Encoding($false)))
}

$scenarios = @(
    @{
        name = "CAD+Web Fullstack"
        model = "gemini-4-neon-medium"
        steps = @("调研 CAD 装配与接口规范", "编写控制器与前端代码", "执行 FEA 仿真与单元测试", "打包部署到 Netlify")
        tools = @("read_file", "edit_file", "mcp_cad_cad_calculix_gmsh_run_fea", "mcp_netlify_deploy_services_updater")
    },
    @{
        name = "DB Migration + Retry"
        model = "gemini-4-carbon-high"
        steps = @("分析数据库表结构", "编写 Supabase 迁移脚本", "执行构建与迁移验证", "推送发布上线")
        tools = @("search_web", "write_file", "run_command", "mcp_supabase_apply_migration")
    }
)

$runSw = [System.Diagnostics.Stopwatch]::StartNew()
$lastReportSec = -60.0
$wfIdx = 0

try {
    while ($runSw.Elapsed.TotalSeconds -lt $totalSeconds) {
        $wfIdx++
        $sc = $scenarios[$wfIdx % $scenarios.Count]
        $convId = "stress-conv-" + ($wfIdx % 4)
        $model = $sc.model

        # SessionStart
        Invoke-Collector (@{ conversationId = $convId; hookEventName = "SessionStart"; modelName = $model } | ConvertTo-Json -Compress) | Out-Null

        for ($s = 0; $s -lt $sc.steps.Count; $s++) {
            if ($runSw.Elapsed.TotalSeconds -ge $totalSeconds) { break }

            # Build update_steps list
            $stepList = @()
            for ($k = 0; $k -lt $sc.steps.Count; $k++) {
                $st = if ($k -lt $s) { "done" } elseif ($k -eq $s) { "in_progress" } else { "pending" }
                $stepList += @{ title = $sc.steps[$k]; status = $st }
            }

            # PreInvocation
            Invoke-Collector (@{ conversationId = $convId; hookEventName = "PreInvocation"; invocationNum = ($s + 1); modelName = $model } | ConvertTo-Json -Compress) | Out-Null
            Start-Sleep -Milliseconds $PauseMsBetweenEvents
            # PostInvocation
            Invoke-Collector (@{ conversationId = $convId; hookEventName = "PostInvocation"; invocationNum = ($s + 1); modelName = $model } | ConvertTo-Json -Compress) | Out-Null

            # update_steps tool
            $updPayload = @{
                conversationId = $convId
                hookEventName = "PreToolUse"
                modelName = $model
                toolCall = @{ id = "u-$wfIdx-$s"; name = "update_steps"; args = @{ steps = $stepList } }
            } | ConvertTo-Json -Depth 6 -Compress
            Invoke-Collector $updPayload | Out-Null

            # Domain tool execution (inject simulated error on every 3rd workflow's verification step)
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
            if ($isErr) { $postToolObj["error"] = "exit status 1: unit test assertion failed" }
            Invoke-Collector ($postToolObj | ConvertTo-Json -Depth 5 -Compress) | Out-Null
        }

        # Verify MCP Server live state & per-step attribution
        $mcpReq = (@{
            jsonrpc = "2.0"
            id = $wfIdx
            method = "tools/call"
            params = @{ name = "eta_get_live_state"; arguments = @{ conversationId = $convId } }
        } | ConvertTo-Json -Depth 5 -Compress)
        $mcpOut = $mcpReq | & $mcpExe --data-dir $tempData --plugin-root $repoRoot
        try {
            $mcpObj = $mcpOut | ConvertFrom-Json
            if ($mcpObj.result -and $mcpObj.result.structuredContent -and $mcpObj.result.structuredContent.eta.totalMinSec -ne $null) {
                $mcpChecksPassed++
                $stepAttributionChecks++
                $stepsArr = $mcpObj.result.structuredContent.steps
                if ($stepsArr -and $stepsArr.Count -gt 0 -and ($stepsArr[0].categoryLabel -ne $null)) {
                    $stepAttributionPassed++
                }
            }
            else {
                $mcpChecksFailed++
            }
        }
        catch {
            $mcpChecksFailed++
        }

        # Stop
        Invoke-Collector (@{ conversationId = $convId; hookEventName = "Stop"; terminationReason = "NO_TOOL_CALL"; modelName = $model } | ConvertTo-Json -Compress) | Out-Null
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
