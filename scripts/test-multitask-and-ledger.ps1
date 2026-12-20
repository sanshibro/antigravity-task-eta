$ErrorActionPreference = "Stop"
[Console]::InputEncoding = [System.Text.UTF8Encoding]::new($false)
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
$OutputEncoding = [System.Text.UTF8Encoding]::new($false)

$repoRoot = Split-Path -Parent $PSScriptRoot
& (Join-Path $repoRoot "scripts\install-global.ps1")

$col = Join-Path $env:USERPROFILE ".gemini\config\plugins\task-eta\bin\eta-collector.exe"
$mcp = Join-Path $env:USERPROFILE ".gemini\config\plugins\task-eta\bin\eta-mcp-server.exe"

$tmp = Join-Path $env:TEMP ("eta-multitask-test-" + [guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Force -Path $tmp | Out-Null
$env:PLUGIN_DATA = $tmp

function Send-Hook([hashtable]$obj) {
    ($obj | ConvertTo-Json -Depth 7 -Compress) | & $col | Out-Null
}

function Query-State([string]$cid = "") {
    $argsObj = @{}
    if ($cid -ne "") { $argsObj["conversationId"] = $cid }
    $req = (@{
        jsonrpc = "2.0"; id = 1; method = "tools/call"
        params = @{ name = "eta_get_live_state"; arguments = $argsObj }
    } | ConvertTo-Json -Depth 6 -Compress)
    $raw = $req | & $mcp --data-dir $tmp --plugin-root $repoRoot
    return ($raw | ConvertFrom-Json).result.structuredContent
}

try {
    $histDir = Join-Path $tmp "history"
    New-Item -ItemType Directory -Force -Path $histDir | Out-Null
    $seed = '{"turn_qa_plan:gemini-4-carbon-high":4.0,"cat:coding":2.0,"cat:deployment":2.0}'
    [System.IO.File]::WriteAllText((Join-Path $histDir "ewma.json"), $seed, (New-Object System.Text.UTF8Encoding($false)))

    Write-Host "1. Launching 3 concurrent tasks (Alpha, Beta, Gamma)..."
    Send-Hook @{ conversationId="conv-alpha-cad"; hookEventName="SessionStart"; modelName="gemini-4-carbon-high"; lastUserInput="Optimize drone top plate FEA mesh" }
    Send-Hook @{ conversationId="conv-alpha-cad"; hookEventName="PreInvocation"; invocationNum=0; modelName="gemini-4-carbon-high"; lastUserInput="Optimize drone top plate FEA mesh" }

    Send-Hook @{ conversationId="conv-beta-netlify"; hookEventName="SessionStart"; modelName="gemini-4-carbon-high"; lastUserInput="Deploy serverless API to Netlify edge" }
    Send-Hook @{ conversationId="conv-beta-netlify"; hookEventName="PreToolUse"; modelName="gemini-4-carbon-high"; toolCall=@{ id="s1"; name="update_steps"; args=@{ steps=@(
        @{ title="Configure edge routes"; status="in_progress" },
        @{ title="Deploy and verify production"; status="pending" }
    ) } } }
    Send-Hook @{ conversationId="conv-beta-netlify"; hookEventName="PostToolUse"; modelName="gemini-4-carbon-high"; toolCall=@{ id="s1"; name="update_steps"; args=@{} } }
    Send-Hook @{ conversationId="conv-beta-netlify"; hookEventName="PreInvocation"; invocationNum=1; modelName="gemini-4-carbon-high" }

    Send-Hook @{ conversationId="conv-gamma-plan"; hookEventName="SessionStart"; modelName="gemini-4-carbon-high"; lastUserInput="Plan multi-agent architecture" }
    Send-Hook @{ conversationId="conv-gamma-plan"; hookEventName="PreInvocation"; invocationNum=0; modelName="gemini-4-carbon-high"; lastUserInput="Plan multi-agent architecture" }

    Start-Sleep -Seconds 3
    $stAll = Query-State ""
    Write-Host "   ActiveTaskCount = $($stAll._activeTaskCount) (Expected: 3)"
    if ([int]$stAll._activeTaskCount -ne 3) { throw "Expected 3 active concurrent tasks, got $($stAll._activeTaskCount)" }

    foreach ($t in $stAll._concurrentTasks) {
        Write-Host "   [Concurrent Live] $($t.conversationId) | '$($t.title)' | $($t.progressPercent)% | Elapsed=$($t.elapsedSec)s | Rem=~$($t.etaPointSec)s"
        if ([int]$t.elapsedSec -lt 1) { throw "Expected live 1Hz interpolated elapsedSec >= 1 for $($t.conversationId)" }
    }

    Write-Host "2. Testing UI task pinning (switching detail view to conv-alpha-cad while Beta & Gamma run)..."
    $stAlpha = Query-State "conv-alpha-cad"
    if ($stAlpha.conversationId -ne "conv-alpha-cad") { throw "Expected pinned conv-alpha-cad, got $($stAlpha.conversationId)" }
    if ([int]$stAlpha._activeTaskCount -ne 3) { throw "Expected _activeTaskCount=3 while viewing pinned task" }

    Write-Host "3. Completing Gamma (latest hook); verifying Auto-Follow immediately prefers still-running Alpha/Beta..."
    Send-Hook @{ conversationId="conv-gamma-plan"; hookEventName="PostInvocation"; invocationNum=0; modelName="gemini-4-carbon-high" }
    Send-Hook @{ conversationId="conv-gamma-plan"; hookEventName="Stop"; fullyIdle=$true; terminationReason="NO_TOOL_CALL"; modelName="gemini-4-carbon-high" }

    $stAutoAfterGamma = Query-State ""
    Write-Host "   Auto-selected after Gamma finished: $($stAutoAfterGamma.conversationId) (Status=$($stAutoAfterGamma.status), ActiveCount=$($stAutoAfterGamma._activeTaskCount))"
    if ($stAutoAfterGamma.conversationId -eq "conv-gamma-plan") { throw "Auto-follow stayed on finished conv-gamma-plan instead of switching to still-running task!" }
    if ([int]$stAutoAfterGamma._activeTaskCount -ne 2) { throw "Expected 2 active tasks remaining, got $($stAutoAfterGamma._activeTaskCount)" }

    Write-Host "4. Completing Alpha and Beta; verifying Historical Accuracy Ledger..."
    Start-Sleep -Seconds 1
    Send-Hook @{ conversationId="conv-alpha-cad"; hookEventName="PostInvocation"; invocationNum=0; modelName="gemini-4-carbon-high" }
    Send-Hook @{ conversationId="conv-alpha-cad"; hookEventName="Stop"; fullyIdle=$true; terminationReason="NO_TOOL_CALL"; modelName="gemini-4-carbon-high" }

    Send-Hook @{ conversationId="conv-beta-netlify"; hookEventName="PostToolUse"; modelName="gemini-4-carbon-high"; toolCall=@{ id="s2"; name="update_steps"; args=@{ steps=@(
        @{ title="Configure edge routes"; status="done" },
        @{ title="Deploy and verify production"; status="done" }
    ) } } }
    Send-Hook @{ conversationId="conv-beta-netlify"; hookEventName="Stop"; fullyIdle=$true; terminationReason="NO_TOOL_CALL"; modelName="gemini-4-carbon-high" }

    $stFinal = Query-State ""
    $ledger = $stFinal._accuracyLedger
    Write-Host "   Accuracy Ledger: TotalSamples=$($ledger.totalSamples) | LearnedBuckets=$($ledger.learnedBuckets) | AvgAccuracy=$($ledger.avgAccuracyPct)%"
    foreach ($r in $ledger.recent) {
        Write-Host "   [Ledger Row] '$($r.taskTitle)' [$($r.baselineSource)] | Pred ~$($r.initialMidSec)s -> Actual $($r.actualTotalSec)s | Acc=$($r.accuracyPct)%"
    }
    if ([int]$ledger.totalSamples -lt 3) { throw "Expected >= 3 ledger samples, got $($ledger.totalSamples)" }

    Write-Host "ALL MULTI-TASK & ACCURACY LEDGER TESTS PASSED!"
}
finally {
    Remove-Item -Recurse -Force $tmp -ErrorAction SilentlyContinue
}
