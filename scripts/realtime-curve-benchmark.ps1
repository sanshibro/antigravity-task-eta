$ErrorActionPreference = "Stop"
[Console]::InputEncoding = [System.Text.UTF8Encoding]::new($false)
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
$OutputEncoding = [System.Text.UTF8Encoding]::new($false)

$repoRoot = Split-Path -Parent $PSScriptRoot
& (Join-Path $repoRoot "scripts\install-global.ps1")

$col = Join-Path $env:USERPROFILE ".gemini\config\plugins\task-eta\bin\eta-collector.exe"
$mcp = Join-Path $env:USERPROFILE ".gemini\config\plugins\task-eta\bin\eta-mcp-server.exe"
$outJsonPath = Join-Path $repoRoot "reports\realtime-curves.json"
New-Item -ItemType Directory -Force -Path (Split-Path -Parent $outJsonPath) | Out-Null

$tmp = Join-Path $env:TEMP ("eta-realtime-bench-" + [guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Force -Path $tmp | Out-Null
$env:PLUGIN_DATA = $tmp

function Send-Hook([hashtable]$obj) {
    ($obj | ConvertTo-Json -Depth 7 -Compress) | & $col | Out-Null
}

function Poll-State([string]$cid) {
    $req = (@{
        jsonrpc = "2.0"; id = 1; method = "tools/call"
        params = @{ name = "eta_get_live_state"; arguments = @{ conversationId = $cid } }
    } | ConvertTo-Json -Depth 5 -Compress)
    $raw = $req | & $mcp --data-dir $tmp --plugin-root $repoRoot
    return ($raw | ConvertFrom-Json).result.structuredContent
}

try {
    # Seed realistic calibrated priors for 20s QA turn and 28s 4-step build turn so we measure real wall-clock curve realism!
    $histDir = Join-Path $tmp "history"
    New-Item -ItemType Directory -Force -Path $histDir | Out-Null
    $seedEwma = @{
        "turn_qa_plan:gemini-4-carbon-high" = 16.0
        "cat:research" = 4.0
        "cat:coding" = 7.0
        "cat:verification" = 8.0
        "cat:deployment" = 5.0
        "model:gemini-4-carbon-high" = 5.0
    } | ConvertTo-Json -Compress
    [System.IO.File]::WriteAllText((Join-Path $histDir "ewma.json"), $seedEwma, (New-Object System.Text.UTF8Encoding($false)))

    # =========================================================================
    # SCENARIO 1: Pure Internal Planning / Q&A (16s real wall-clock, 1s polling, ZERO intermediate hooks)
    # =========================================================================
    Write-Host "Running Scenario 1: 16s Pure Planning / Thinking Curve (1s live sampling)..."
    $c1 = "bench-qa-16s"
    $p1 = "Please plan and explain a detailed testing architecture proposal"
    $sw1 = [System.Diagnostics.Stopwatch]::StartNew()
    Send-Hook @{ conversationId=$c1; hookEventName="SessionStart"; modelName="gemini-4-carbon-high"; lastUserInput=$p1 }
    Send-Hook @{ conversationId=$c1; hookEventName="PreInvocation"; invocationNum=0; modelName="gemini-4-carbon-high"; lastUserInput=$p1 }

    $curve1 = @()
    for ($sec = 1; $sec -le 15; $sec++) {
        while ($sw1.Elapsed.TotalSeconds -lt $sec) { Start-Sleep -Milliseconds 50 }
        $st = Poll-State $c1
        $curve1 += @{
            wallSec = [math]::Round($sw1.Elapsed.TotalSeconds, 2)
            dispElapsed = [int]$st.eta.elapsedSec
            dispPct = [int]$st.eta.progressPercent
            predTotal = [int]$st.eta.totalPointSec
            predMin = [int]$st.eta.totalMinSec
            predMax = [int]$st.eta.totalMaxSec
            status = [string]$st.status
        }
    }
    while ($sw1.Elapsed.TotalSeconds -lt 16.0) { Start-Sleep -Milliseconds 50 }
    Send-Hook @{ conversationId=$c1; hookEventName="PostInvocation"; invocationNum=0; modelName="gemini-4-carbon-high" }
    Send-Hook @{ conversationId=$c1; hookEventName="Stop"; fullyIdle=$true; terminationReason="NO_TOOL_CALL"; modelName="gemini-4-carbon-high" }
    $sw1.Stop()
    $stEnd1 = Poll-State $c1
    $actualT1 = [math]::Round($sw1.Elapsed.TotalSeconds, 2)
    $curve1 += @{
        wallSec = $actualT1; dispElapsed = [int]$stEnd1.eta.elapsedSec; dispPct = [int]$stEnd1.eta.progressPercent
        predTotal = [int]$stEnd1.eta.totalPointSec; predMin = [int]$stEnd1.eta.totalMinSec; predMax = [int]$stEnd1.eta.totalMaxSec; status = [string]$stEnd1.status
    }

    # =========================================================================
    # SCENARIO 2: 4-Step Multi-Stage Coding + Overrun + Error Retry (26s real wall-clock, 1s polling)
    # =========================================================================
    Write-Host "Running Scenario 2: 26s 4-Step Coding + Overrun + Error Retry Curve (1s live sampling)..."
    $c2 = "bench-steps-26s"
    $p2 = "Implement collector refactor, compile build, verify tests, and deploy push"
    $stepTitles = @("Research existing codebase", "Implement core estimator", "Compile build and run verification tests", "Deploy and push release")
    $stepScheduleSec = @(0, 4, 11, 21) # Step 3 runs 10s (overruns 8s prior + hits 1 error at t=16s!)
    $sw2 = [System.Diagnostics.Stopwatch]::StartNew()
    Send-Hook @{ conversationId=$c2; hookEventName="SessionStart"; modelName="gemini-4-carbon-high"; lastUserInput=$p2 }
    Send-Hook @{ conversationId=$c2; hookEventName="PreInvocation"; invocationNum=0; modelName="gemini-4-carbon-high"; lastUserInput=$p2 }

    $curve2 = @()
    $curStepIdx = -1
    $injectedErr = $false

    for ($sec = 1; $sec -le 25; $sec++) {
        # Trigger real step transitions at scheduled wall-clock seconds
        for ($k = 0; $k -lt 4; $k++) {
            if ($sec -ge $stepScheduleSec[$k] -and $curStepIdx -lt $k) {
                $curStepIdx = $k
                $sArr = @()
                for ($j = 0; $j -lt 4; $j++) {
                    $stVal = if ($j -lt $k) { "done" } elseif ($j -eq $k) { "in_progress" } else { "pending" }
                    $sArr += @{ title = $stepTitles[$j]; status = $stVal }
                }
                Send-Hook @{ conversationId=$c2; hookEventName="PreToolUse"; modelName="gemini-4-carbon-high"; toolCall=@{ id="u-$k"; name="update_steps"; args=@{ steps=$sArr } } }
                Send-Hook @{ conversationId=$c2; hookEventName="PostToolUse"; modelName="gemini-4-carbon-high"; toolCall=@{ id="u-$k"; name="update_steps"; args=@{ steps=$sArr } } }
                Send-Hook @{ conversationId=$c2; hookEventName="PreInvocation"; invocationNum=($k+1); modelName="gemini-4-carbon-high" }
            }
        }
        # Inject real compile error at t = 16s during Step 3!
        if ($sec -eq 16 -and -not $injectedErr) {
            $injectedErr = $true
            Send-Hook @{ conversationId=$c2; hookEventName="PreToolUse"; modelName="gemini-4-carbon-high"; toolCall=@{ id="err-1"; name="run_command"; args=@{ CommandLine="csc.exe" } } }
            Send-Hook @{ conversationId=$c2; hookEventName="PostToolUse"; error="CS1002: ; expected"; modelName="gemini-4-carbon-high"; toolCall=@{ id="err-1"; name="run_command"; args=@{ CommandLine="csc.exe" } } }
            Send-Hook @{ conversationId=$c2; hookEventName="PreInvocation"; invocationNum=9; modelName="gemini-4-carbon-high" }
        }
        # Recover from error at t = 19s!
        if ($sec -eq 19) {
            Send-Hook @{ conversationId=$c2; hookEventName="PreToolUse"; modelName="gemini-4-carbon-high"; toolCall=@{ id="ok-1"; name="run_command"; args=@{ CommandLine="csc.exe" } } }
            Send-Hook @{ conversationId=$c2; hookEventName="PostToolUse"; modelName="gemini-4-carbon-high"; toolCall=@{ id="ok-1"; name="run_command"; args=@{ CommandLine="csc.exe" } } }
            Send-Hook @{ conversationId=$c2; hookEventName="PreInvocation"; invocationNum=10; modelName="gemini-4-carbon-high" }
        }

        while ($sw2.Elapsed.TotalSeconds -lt $sec) { Start-Sleep -Milliseconds 50 }
        $st2 = Poll-State $c2
        $curve2 += @{
            wallSec = [math]::Round($sw2.Elapsed.TotalSeconds, 2)
            dispElapsed = [int]$st2.eta.elapsedSec
            dispPct = [int]$st2.eta.progressPercent
            predTotal = [int]$st2.eta.totalPointSec
            predMin = [int]$st2.eta.totalMinSec
            predMax = [int]$st2.eta.totalMaxSec
            status = [string]$st2.status
        }
    }

    while ($sw2.Elapsed.TotalSeconds -lt 26.0) { Start-Sleep -Milliseconds 50 }
    $doneArr = @(); foreach ($t in $stepTitles) { $doneArr += @{ title=$t; status="done" } }
    Send-Hook @{ conversationId=$c2; hookEventName="PostToolUse"; modelName="gemini-4-carbon-high"; toolCall=@{ id="u-end"; name="update_steps"; args=@{ steps=$doneArr } } }
    # Pass fullyIdle = $false to verify idle browser subagent NO LONGER prevents completion!
    Send-Hook @{ conversationId=$c2; hookEventName="Stop"; fullyIdle=$false; terminationReason="NO_TOOL_CALL"; modelName="gemini-4-carbon-high" }
    $sw2.Stop()
    $stEnd2 = Poll-State $c2
    $actualT2 = [math]::Round($sw2.Elapsed.TotalSeconds, 2)
    $curve2 += @{
        wallSec = $actualT2; dispElapsed = [int]$stEnd2.eta.elapsedSec; dispPct = [int]$stEnd2.eta.progressPercent
        predTotal = [int]$stEnd2.eta.totalPointSec; predMin = [int]$stEnd2.eta.totalMinSec; predMax = [int]$stEnd2.eta.totalMaxSec; status = [string]$stEnd2.status
    }

    # =========================================================================
    # SCENARIO 3: User Cancel Freeze Test (4s run -> USER_CANCELED with fullyIdle=false -> 4s post-cancel watch)
    # =========================================================================
    Write-Host "Running Scenario 3: User Cancel Immediate Freeze Test (with idle subagent fullyIdle=false)..."
    $c3 = "bench-cancel-freeze"
    $sw3 = [System.Diagnostics.Stopwatch]::StartNew()
    Send-Hook @{ conversationId=$c3; hookEventName="SessionStart"; modelName="gemini-4-carbon-high"; lastUserInput="plan test" }
    Send-Hook @{ conversationId=$c3; hookEventName="PreInvocation"; invocationNum=0; modelName="gemini-4-carbon-high"; lastUserInput="plan test" }

    $curve3 = @()
    for ($sec = 1; $sec -le 8; $sec++) {
        if ($sec -eq 4) {
            while ($sw3.Elapsed.TotalSeconds -lt 4.0) { Start-Sleep -Milliseconds 40 }
            Send-Hook @{ conversationId=$c3; hookEventName="Stop"; fullyIdle=$false; terminationReason="USER_CANCELED"; modelName="gemini-4-carbon-high" }
        }
        while ($sw3.Elapsed.TotalSeconds -lt $sec) { Start-Sleep -Milliseconds 40 }
        $st3 = Poll-State $c3
        $curve3 += @{
            wallSec = [math]::Round($sw3.Elapsed.TotalSeconds, 2)
            dispElapsed = [int]$st3.eta.elapsedSec
            dispPct = [int]$st3.eta.progressPercent
            status = [string]$st3.status
        }
    }
    $sw3.Stop()

    # =========================================================================
    # SCENARIO 4: Mid-Stream Hard Cancel WITHOUT Stop Hook (Host transcript.jsonl CANCELED detection)
    # =========================================================================
    Write-Host "Running Scenario 4: Mid-Stream Hard Abort (No Stop Hook, transcript.jsonl status=CANCELED auto-freeze)..."
    $c4 = "bench-hard-abort-wal"
    $mockAgyDir = Join-Path $tmp "mock_agy"
    $mockLogDir = Join-Path $mockAgyDir "brain\$c4\.system_generated\logs"
    New-Item -ItemType Directory -Force -Path $mockLogDir | Out-Null
    $env:AGY_SUMMARY_DIR = $mockAgyDir
    $trPath = Join-Path $mockLogDir "transcript.jsonl"
    [System.IO.File]::WriteAllText($trPath, "{`"step_index`":1,`"source`":`"USER_EXPLICIT`",`"type`":`"USER_INPUT`",`"status`":`"DONE`"}`n", (New-Object System.Text.UTF8Encoding($false)))

    $sw4 = [System.Diagnostics.Stopwatch]::StartNew()
    Send-Hook @{ conversationId=$c4; hookEventName="SessionStart"; modelName="gemini-4-carbon-high"; lastUserInput="plan test" }
    Send-Hook @{ conversationId=$c4; hookEventName="PreInvocation"; invocationNum=0; modelName="gemini-4-carbon-high"; lastUserInput="plan test" }

    $curve4 = @()
    for ($sec = 1; $sec -le 8; $sec++) {
        if ($sec -eq 4) {
            # Simulate user clicking red Stop button mid-LLM-stream: NO Stop hook fires, Antigravity appends status=CANCELED to transcript.jsonl!
            [System.IO.File]::AppendAllText($trPath, "{`"step_index`":2,`"source`":`"MODEL`",`"type`":`"PLANNER_RESPONSE`",`"status`":`"CANCELED`"}`n", (New-Object System.Text.UTF8Encoding($false)))
        }
        while ($sw4.Elapsed.TotalSeconds -lt $sec) { Start-Sleep -Milliseconds 40 }
        $st4 = Poll-State $c4
        $curve4 += @{
            wallSec = [math]::Round($sw4.Elapsed.TotalSeconds, 2)
            dispElapsed = [int]$st4.eta.elapsedSec
            dispPct = [int]$st4.eta.progressPercent
            status = [string]$st4.status
        }
    }
    $sw4.Stop()
    Remove-Item Env:\AGY_SUMMARY_DIR -ErrorAction SilentlyContinue

    # Compute Quantitative Realism Metrics
    function Calc-Rmse($curve, $actualTotal) {
        $sumSq = 0.0
        $backJumps = 0
        $maxFreezeSec = 0
        $curFreeze = 0
        $prevP = -1
        foreach ($pt in $curve) {
            $truePct = ($pt.wallSec / $actualTotal) * 100.0
            $err = [double]$pt.dispPct - $truePct
            $sumSq += ($err * $err)
            if ($prevP -ge 0) {
                if ($pt.dispPct -lt $prevP -and $pt.status -ne "retrying") { $backJumps++ }
                if ($pt.dispPct -eq $prevP) { $curFreeze++; if ($curFreeze -gt $maxFreezeSec) { $maxFreezeSec = $curFreeze } } else { $curFreeze = 0 }
            }
            $prevP = $pt.dispPct
        }
        return @{
            pctRmse = [math]::Round([math]::Sqrt($sumSq / $curve.Count), 2)
            backwardJumps = $backJumps
            maxFreezeSec = $maxFreezeSec
            midPredTotal = $curve[[int]($curve.Count / 2)].predTotal
            actualTotal = $actualTotal
            midTotalErrorPct = [math]::Round(([math]::Abs($curve[[int]($curve.Count / 2)].predTotal - $actualTotal) / $actualTotal) * 100.0, 1)
        }
    }

    $m1 = Calc-Rmse $curve1 $actualT1
    $m2 = Calc-Rmse $curve2 $actualT2
    $cancelElapsedAt4 = $curve3[3].dispElapsed
    $cancelElapsedAt8 = $curve3[7].dispElapsed
    $postCancelDrift = $cancelElapsedAt8 - $cancelElapsedAt4

    $walAbortElapsedAt4 = $curve4[3].dispElapsed
    $walAbortElapsedAt8 = $curve4[7].dispElapsed
    $walPostAbortDrift = $walAbortElapsedAt8 - $walAbortElapsedAt4

    $summary = @{
        generatedAt = (Get-Date).ToString("yyyy-MM-dd HH:mm:ss")
        version = "0.2.5"
        scenario1_qa = @{ metrics = $m1; curve = $curve1 }
        scenario2_multistep_retry = @{ metrics = $m2; curve = $curve2; finalStatus = $stEnd2.status }
        scenario3_cancel = @{
            elapsedAtCancelSec = $cancelElapsedAt4
            elapsed4sAfterCancelSec = $cancelElapsedAt8
            postCancelDriftSec = $postCancelDrift
            statusAfterCancel = $curve3[7].status
            curve = $curve3
        }
        scenario4_hard_abort_wal = @{
            elapsedAtAbortSec = $walAbortElapsedAt4
            elapsed4sAfterAbortSec = $walAbortElapsedAt8
            postAbortDriftSec = $walPostAbortDrift
            statusAfterAbort = $curve4[7].status
            curve = $curve4
        }
    }

    [System.IO.File]::WriteAllText($outJsonPath, ($summary | ConvertTo-Json -Depth 8), (New-Object System.Text.UTF8Encoding($false)))

    Write-Host "=== REAL-TIME CURVE BENCHMARK SUMMARY ==="
    Write-Host "Scenario 1 (16s Pure Planning) : Pct RMSE = $($m1.pctRmse)% | Mid-Point Total Error = $($m1.midTotalErrorPct)% (Pred $($m1.midPredTotal)s vs Actual $($m1.actualTotal)s) | BackwardJumps = $($m1.backwardJumps) | MaxFreeze = $($m1.maxFreezeSec)s"
    Write-Host "Scenario 2 (26s 4-Step+Retry)  : Pct RMSE = $($m2.pctRmse)% | Mid-Point Total Error = $($m2.midTotalErrorPct)% (Pred $($m2.midPredTotal)s vs Actual $($m2.actualTotal)s) | FinalStatus = $($stEnd2.status) | MaxFreeze = $($m2.maxFreezeSec)s"
    Write-Host "Scenario 3 (Stop Hook Cancel)  : At Cancel(4s)=${cancelElapsedAt4}s -> At 8s=${cancelElapsedAt8}s (Post-Cancel Drift = ${postCancelDrift}s, Status = $($curve3[7].status))"
    Write-Host "Scenario 4 (Hard WAL Cancel)   : At Abort(4s)=${walAbortElapsedAt4}s -> At 8s=${walAbortElapsedAt8}s (Post-Abort Drift = ${walPostAbortDrift}s, Status = $($curve4[7].status))"
}
finally {
    Remove-Item -Recurse -Force $tmp -ErrorAction SilentlyContinue
}
