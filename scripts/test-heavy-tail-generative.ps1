$ErrorActionPreference = "Stop"
[Console]::InputEncoding = [System.Text.UTF8Encoding]::new($false)
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
$OutputEncoding = [System.Text.UTF8Encoding]::new($false)

$PluginRoot = Split-Path -Parent $PSScriptRoot
$Collector = Join-Path $PluginRoot "bin\eta-collector.exe"
$Server = Join-Path $PluginRoot "bin\eta-mcp-server.exe"

$TempData = Join-Path $env:TEMP ("task-eta-pelican-test-" + [guid]::NewGuid().ToString("N").Substring(0, 8))
New-Item -ItemType Directory -Force -Path (Join-Path $TempData "history") | Out-Null
New-Item -ItemType Directory -Force -Path (Join-Path $TempData "state") | Out-Null

# Copy live trained ml_model.json if available so we test exact supervised + heavy-tail interaction
$LiveMl = Join-Path $env:USERPROFILE ".gemini\antigravity\plugin_data\task-eta\history\ml_model.json"
if (Test-Path $LiveMl) {
    Copy-Item $LiveMl (Join-Path $TempData "history\ml_model.json") -Force
}
$env:PLUGIN_DATA = $TempData

function Invoke-Hook([string]$json) {
    $out = $json | & $Collector
    if ($LASTEXITCODE -ne 0) { throw "Collector failed" }
    return $out
}

function Get-LiveState([string]$cid) {
    $req = '{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"eta_get_live_state","arguments":{"conversationId":"' + $cid + '"}}}'
    $raw = $req | & $Server
    return (($raw | ConvertFrom-Json).result.structuredContent)
}

$cid = "pelican-bench-01"
# "帮我画一个鹈鹕骑自行车" in JSON unicode escape (100% PS5.1 codepage-safe)
$pelicanPromptJson = "\u5e2e\u6211\u753b\u4e00\u4e2a\u9e48\u9e55\u9a91\u81ea\u884c\u8f66"
$now = [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds()

Write-Host "=== Step A: t=0s User submits Pelican Riding a Bicycle ==="
Invoke-Hook ('{"hookEventName":"PreInvocation","conversationId":"' + $cid + '","modelName":"gemini-4-carbon-high","invocationNum":0,"lastUserInput":"' + $pelicanPromptJson + '"}') | Out-Null
$s0 = Get-LiveState $cid
Write-Host ("t=0s | Archetype=" + $s0.taskArchetype + " | Baseline=" + $s0.initialTotalMinSec + "s-" + $s0.initialTotalMaxSec + "s | Factors=" + ($s0.eta.mlTopFactors -join ", "))
if ($s0.taskArchetype -ne "generative_visual") { throw ("Expected generative_visual at t=0s, got " + $s0.taskArchetype) }
if ($s0.initialTotalMinSec -lt 110) { throw ("Expected generative_visual baseline >= 110s, got " + $s0.initialTotalMinSec) }

Write-Host "=== Step B: t=10s Agent reads generative_ui/SKILL.md and enters Turn 2 Long Thinking ==="
# Backdate state by 10s to simulate 10s initial planning before read_file(SKILL.md)
$stPath = Join-Path $TempData ("state\" + $cid + ".json")
$rawSt = Get-Content $stPath -Raw -Encoding UTF8 | ConvertFrom-Json
$rawSt.updatedAtMs = [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds() - 10000
$rawSt.currentInvocationStartMs = $rawSt.updatedAtMs
[System.IO.File]::WriteAllText($stPath, ($rawSt | ConvertTo-Json -Depth 10 -Compress), (New-Object System.Text.UTF8Encoding($false)))

Invoke-Hook ('{"hookEventName":"PreToolUse","conversationId":"' + $cid + '","modelName":"gemini-4-carbon-high","invocationNum":0,"toolCall":{"id":"r1","name":"read_file","args":{"Path":"C:\\Users\\Administrator\\.gemini\\antigravity\\builtin\\skills\\generative_ui\\SKILL.md"}}}') | Out-Null
Invoke-Hook ('{"hookEventName":"PostToolUse","conversationId":"' + $cid + '","modelName":"gemini-4-carbon-high","invocationNum":0,"toolCall":{"id":"r1","name":"read_file","args":{"Path":"C:\\Users\\Administrator\\.gemini\\antigravity\\builtin\\skills\\generative_ui\\SKILL.md"}}}') | Out-Null
Invoke-Hook ('{"hookEventName":"PreInvocation","conversationId":"' + $cid + '","modelName":"gemini-4-carbon-high","invocationNum":1,"lastUserInput":"' + $pelicanPromptJson + '"}') | Out-Null

$s10 = Get-LiveState $cid
Write-Host ("t=10s | Archetype=" + $s10.taskArchetype + " | Workflow=" + $s10.detectedSkillWorkflow + " | Phase=" + $s10.eta.phaseLabel)
foreach ($stg in $s10.steps) {
    Write-Host ("  Stage: " + $stg.title + " [" + $stg.status + "] llmMs=" + $stg.llmMs + " coreMs=" + $stg.coreToolMs)
    if ($stg.status -eq "pending" -and ([long]$stg.llmMs -gt 0 -or [long]$stg.coreToolMs -gt 0)) {
        throw ("Ghost non-zero duration detected on pending stage: " + $stg.title)
    }
}
if ($s10.taskArchetype -ne "generative_visual") { throw "SKILL.md read must NOT demote generative_visual to inspect_audit!" }
if ($s10.steps[0].status -ne "done" -or $s10.steps[1].status -ne "in_progress") {
    throw "Expected Stage 1 done and Stage 2 (code/graphic generation) in_progress right after reading SKILL.md!"
}

Write-Host "=== Step C: Simulate t=92s (82s unhooked LLM thinking - exact user screenshot moment!) ==="
$rawSt = Get-Content $stPath -Raw -Encoding UTF8 | ConvertFrom-Json
$shift82 = 82000
$rawSt.updatedAtMs = [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds() - $shift82
$rawSt.lastHookAtMs = $rawSt.updatedAtMs
$rawSt.currentInvocationStartMs = $rawSt.updatedAtMs
[System.IO.File]::WriteAllText($stPath, ($rawSt | ConvertTo-Json -Depth 10 -Compress), (New-Object System.Text.UTF8Encoding($false)))

$s92 = Get-LiveState $cid
Write-Host ("t=92s | Elapsed=" + $s92.eta.elapsedSec + "s | Pct=" + $s92.eta.progressPercent + "% | TotalEst=" + $s92.eta.totalPointSec + "s (" + $s92.eta.totalMinSec + "s-" + $s92.eta.totalMaxSec + "s) | Rem=" + $s92.eta.etaPointSec + "s (" + $s92.eta.etaMinSec + "s-" + $s92.eta.etaMaxSec + "s) | Conf=" + $s92.eta.confidence)
Write-Host ("  Active Stage 2 llmMs=" + [math]::Round($s92.steps[1].llmMs / 1000.0, 1) + "s | Pending Stage 3 llmMs=" + $s92.steps[2].llmMs)
if ($s92.eta.progressPercent -gt 68) { throw ("Pre-deliverable progress exceeded 68% cap: " + $s92.eta.progressPercent) }
if ($s92.eta.etaPointSec -lt 45) { throw ("Remaining estimate collapsed too low at t=92s: " + $s92.eta.etaPointSec) }
if ($s92.eta.confidence -eq "high") { throw "Confidence must NOT be 'high' during 82s unhooked LLM thinking!" }

Write-Host "=== Step D: Simulate t=230s (220s deep heavy-tail LLM generation overrun before write_file) ==="
$rawSt = Get-Content $stPath -Raw -Encoding UTF8 | ConvertFrom-Json
$shift220 = 220000
$rawSt.updatedAtMs = [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds() - $shift220
$rawSt.lastHookAtMs = $rawSt.updatedAtMs
$rawSt.currentInvocationStartMs = $rawSt.updatedAtMs
[System.IO.File]::WriteAllText($stPath, ($rawSt | ConvertTo-Json -Depth 10 -Compress), (New-Object System.Text.UTF8Encoding($false)))

$s230 = Get-LiveState $cid
Write-Host ("t=230s | Elapsed=" + $s230.eta.elapsedSec + "s | Pct=" + $s230.eta.progressPercent + "% | TotalEst=" + $s230.eta.totalPointSec + "s (" + $s230.eta.totalMinSec + "s-" + $s230.eta.totalMaxSec + "s) | Rem=" + $s230.eta.etaPointSec + "s (" + $s230.eta.etaMinSec + "s-" + $s230.eta.etaMaxSec + "s) | Conf=" + $s230.eta.confidence + " (" + $s230.eta.confidenceReason + ")")
if ($s230.eta.progressPercent -gt 68) { throw ("Pre-deliverable progress exceeded 68% cap at t=230s: " + $s230.eta.progressPercent) }
if ($s230.eta.etaPointSec -lt 60) { throw ("Heavy-tail survival failed to reserve remaining time at t=230s: " + $s230.eta.etaPointSec) }
if ($s230.eta.confidence -ne "low") { throw ("Expected low confidence during 220s overrun, got " + $s230.eta.confidence) }

Write-Host "=== Step E: t=274s write_file executes -> deliverable cap unlocks cleanly! ==="
Invoke-Hook ('{"hookEventName":"PreToolUse","conversationId":"' + $cid + '","modelName":"gemini-4-carbon-high","invocationNum":1,"toolCall":{"id":"w1","name":"write_file","args":{"Path":"pelican.html"}}}') | Out-Null
Invoke-Hook ('{"hookEventName":"PostToolUse","conversationId":"' + $cid + '","modelName":"gemini-4-carbon-high","invocationNum":1,"toolCall":{"id":"w1","name":"write_file","args":{"Path":"pelican.html"}}}') | Out-Null
$s274 = Get-LiveState $cid
Write-Host ("t=274s (post-write) | Pct=" + $s274.eta.progressPercent + "% | Stage2=" + $s274.steps[1].status + " | Stage3=" + $s274.steps[2].status)
if ($s274.eta.progressPercent -le 68) { throw ("Progress should advance past 68% once write_file succeeds, got " + $s274.eta.progressPercent) }

Write-Host "=== Step F: HP Printer Scenario - 72s Turn-1 Thinking BEFORE 4-Step update_steps Arrives (Must NOT Lock at 94%!) ==="
$hpCid = "hp-printer-ratchet-01"
$hpPromptJson = "HP 2606sdw \u6253\u5370\u673a\u5b89\u88c5\u9a71\u52a8\u540e\u65e0\u6cd5\u627e\u5230\u6253\u5370\u673a"
Invoke-Hook ('{"hookEventName":"PreInvocation","conversationId":"' + $hpCid + '","modelName":"gemini-4-carbon-high","invocationNum":0,"lastUserInput":"' + $hpPromptJson + '"}') | Out-Null

# Simulate 72s initial thinking before update_steps is called
$hpPath = Join-Path $TempData ("state\" + $hpCid + ".json")
$hpRaw = Get-Content $hpPath -Raw -Encoding UTF8 | ConvertFrom-Json
$hpRaw.updatedAtMs = [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds() - 72000
$hpRaw.currentInvocationStartMs = $hpRaw.updatedAtMs
# Even inject a polluted 94% pre-plan progressPercent to prove immediate self-healing!
$hpRaw.eta.progressPercent = 94
[System.IO.File]::WriteAllText($hpPath, ($hpRaw | ConvertTo-Json -Depth 10 -Compress), (New-Object System.Text.UTF8Encoding($false)))

$stepsPayload = '{"hookEventName":"PreToolUse","conversationId":"' + $hpCid + '","modelName":"gemini-4-carbon-high","invocationNum":0,"toolCall":{"id":"u1","name":"update_steps","args":{"steps":[{"title":"\u68c0\u67e5\u9a71\u52a8\u5b89\u88c5\u72b6\u6001\u4e0e\u7f51\u7edc\u73af\u5883","status":"in_progress"},{"title":"\u626b\u63cf\u5c40\u57df\u7f51\u5b9a\u4f4d\u60e0\u666e\u6253\u5370\u673a","status":"pending"},{"title":"\u914d\u7f6e\u6253\u5370\u673a\u7aef\u53e3\u5e76\u6dfb\u52a0\u6253\u5370\u961f\u5217","status":"pending"},{"title":"\u9a8c\u8bc1\u6253\u5370\u673a\u5c31\u7eea\u72b6\u6001","status":"pending"}]}}}'
Invoke-Hook $stepsPayload | Out-Null
$hpStep1 = Get-LiveState $hpCid
Write-Host ("HP Step 1/4 (72s elapsed) | Pct=" + $hpStep1.eta.progressPercent + "% | StepPct=" + $hpStep1.eta.stepProgressPercent + "% | TotalEst=" + $hpStep1.eta.totalPointSec + "s")
if ($hpStep1.eta.progressPercent -gt 38) {
    throw ("Step 1/4 at 72s must NOT lock at 94%! Got " + $hpStep1.eta.progressPercent + "%")
}

# Advance to Step 2/4 at 113s elapsed
$hpRaw = Get-Content $hpPath -Raw -Encoding UTF8 | ConvertFrom-Json
$hpRaw.updatedAtMs = [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds() - 41000
$hpRaw.currentInvocationStartMs = $hpRaw.updatedAtMs
[System.IO.File]::WriteAllText($hpPath, ($hpRaw | ConvertTo-Json -Depth 10 -Compress), (New-Object System.Text.UTF8Encoding($false)))

$steps2Payload = '{"hookEventName":"PreToolUse","conversationId":"' + $hpCid + '","modelName":"gemini-4-carbon-high","invocationNum":1,"toolCall":{"id":"u2","name":"update_steps","args":{"steps":[{"title":"\u68c0\u67e5\u9a71\u52a8\u5b89\u88c5\u72b6\u6001\u4e0e\u7f51\u7edc\u73af\u5883","status":"done"},{"title":"\u626b\u63cf\u5c40\u57df\u7f51\u5b9a\u4f4d\u60e0\u666e\u6253\u5370\u673a","status":"in_progress"},{"title":"\u914d\u7f6e\u6253\u5370\u673a\u7aef\u53e3\u5e76\u6dfb\u52a0\u6253\u5370\u961f\u5217","status":"pending"},{"title":"\u9a8c\u8bc1\u6253\u5370\u673a\u5c31\u7eea\u72b6\u6001","status":"pending"}]}}}'
Invoke-Hook $steps2Payload | Out-Null
$hpStep2 = Get-LiveState $hpCid
Write-Host ("HP Step 2/4 (113s elapsed) | Pct=" + $hpStep2.eta.progressPercent + "% | StepPct=" + $hpStep2.eta.stepProgressPercent + "% | TotalEst=" + $hpStep2.eta.totalPointSec + "s")
if ($hpStep2.eta.progressPercent -lt 25 -or $hpStep2.eta.progressPercent -gt 58) {
    throw ("Step 2/4 at 113s should be ~35-50%, got " + $hpStep2.eta.progressPercent + "%")
}

Remove-Item -Recurse -Force $TempData -ErrorAction SilentlyContinue
Write-Host "ALL PELICAN HEAVY-TAIL, HP PRINTER RATCHET & CAUSAL STAGE ASSERTIONS PASSED!"
