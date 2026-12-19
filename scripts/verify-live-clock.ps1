param(
    [string]$ConversationId = "8a1d9cf2-d242-4c1f-9b6c-fb3c19643304",
    [string]$RoundLabel = "Round-1"
)

$ErrorActionPreference = "Stop"
[Console]::InputEncoding = [System.Text.UTF8Encoding]::new($false)
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
$OutputEncoding = [System.Text.UTF8Encoding]::new($false)

$dataDir = Join-Path $env:USERPROFILE ".gemini\antigravity\plugin_data\task-eta"
$mcpExe = Join-Path $env:USERPROFILE ".gemini\config\plugins\task-eta\bin\eta-mcp-server.exe"
$repoRoot = Split-Path -Parent $PSScriptRoot
$reportPath = Join-Path $repoRoot "reports\real-conversation-calibration.md"
New-Item -ItemType Directory -Force -Path (Split-Path -Parent $reportPath) | Out-Null

# Wait 3.2 seconds during active command execution to test live in-flight wall-clock interpolation!
Start-Sleep -Milliseconds 3200

$nowMs = [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds()
$req = (@{
    jsonrpc = "2.0"
    id = 1
    method = "tools/call"
    params = @{ name = "eta_get_live_state"; arguments = @{ conversationId = $ConversationId } }
} | ConvertTo-Json -Depth 5 -Compress)

$rawResp = $req | & $mcpExe
$parsed = ($rawResp | ConvertFrom-Json).result
$st = $parsed.structuredContent
$eta = $st.eta

$turnStartMs = [long]$st.turnStartedAtMs
$missionStartMs = if ($st.missionStartedAtMs) { [long]$st.missionStartedAtMs } else { $turnStartMs }
$expTargetSec = if ($st.explicitTargetSec) { [long]$st.explicitTargetSec } else { 0 }
$refStartMs = if ($expTargetSec -gt 0 -and $missionStartMs -gt 0) { $missionStartMs } else { $turnStartMs }
$realTurnWallSec = [math]::Round(($nowMs - $refStartMs) / 1000.0, 2)
$displayedElapsedSec = [double]$eta.elapsedSec
$clockDriftSec = [math]::Round($displayedElapsedSec - $realTurnWallSec, 2)

$llmSec = [math]::Round([long]$st.llmTotalMs / 1000.0, 2)
$toolSec = [math]::Round([long]$st.toolTotalMs / 1000.0, 2)
$componentSumSec = [math]::Round($llmSec + $toolSec, 2)

Write-Host "=== [$RoundLabel] REAL CONVERSATION CLOCK AUDIT ==="
Write-Host "Summary Text        : $($parsed.content[0].text)"
Write-Host "Real Turn Wall-Clock: ${realTurnWallSec}s"
Write-Host "Plugin Displayed    : ${displayedElapsedSec}s (Drift = ${clockDriftSec}s)"
Write-Host "Tracked Components  : LLM=${llmSec}s + Tools=${toolSec}s (Sum=${componentSumSec}s)"
Write-Host "Initial Baseline Est: ~$($eta.initialTotalMinSec)s - $($eta.initialTotalMaxSec)s (source=$($eta.baselineSource))"
Write-Host "Live Total Est      : ~$($eta.totalMinSec)s - $($eta.totalMaxSec)s | Remaining: ~$($eta.etaMinSec)s - $($eta.etaMaxSec)s"

foreach ($s in $st.steps) {
    $durS = [math]::Round([long]$s.durationMs / 1000.0, 1)
    $sLlm = [math]::Round([long]$s.llmMs / 1000.0, 1)
    $sCore = [math]::Round([long]$s.coreToolMs / 1000.0, 1)
    $sCmd = [math]::Round([long]$s.cmdMs / 1000.0, 1)
    Write-Host ("  Step [{0}] {1} ({2}) -> dur={3}s / exp=~{4}s | LLM={5}s File={6}s Cmd={7}s | sub={8}" -f $s.status, $s.title, $s.categoryLabel, $durS, $s.expectedSec, $sLlm, $sCore, $sCmd, $s.currentSubPhase)
}

$ewmaSnapshot = Get-Content (Join-Path $dataDir 'history\ewma.json') -Raw -Encoding UTF8
$lines = @(
    "",
    "## $RoundLabel ($(Get-Date -Format 'yyyy-MM-dd HH:mm:ss'))",
    "- **真实对话挂钟已耗时**: **${realTurnWallSec}s**",
    "- **插件实时面板显示已耗时**: **${displayedElapsedSec}s**（挂钟漂移：**${clockDriftSec}s**）",
    "- **内部子项累计**: LLM 思考 **${llmSec}s** + 工具执行 **${toolSec}s**（合计 **${componentSumSec}s**）",
    "- **初始基线总预估**: ~$($eta.initialTotalMinSec)s - $($eta.initialTotalMaxSec)s（来源：$($eta.baselineSource)）",
    "- **实时修正总耗时**: ~$($eta.totalMinSec)s - $($eta.totalMaxSec)s | **当前显示剩余**: ~$($eta.etaMinSec)s - $($eta.etaMaxSec)s",
    "- **已完成步骤 EWMA 快照**: ``$ewmaSnapshot``"
)
$entry = ($lines -join "`n") + "`n"

if (-not (Test-Path $reportPath)) {
    [System.IO.File]::WriteAllText($reportPath, "# 真实对话时间 vs 插件显示时间 校准迭代报告`n", (New-Object System.Text.UTF8Encoding($false)))
}
[System.IO.File]::AppendAllText($reportPath, $entry, (New-Object System.Text.UTF8Encoding($false)))
