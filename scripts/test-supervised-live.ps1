$ErrorActionPreference = "Stop"
[Console]::InputEncoding = [System.Text.UTF8Encoding]::new($false)
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
$OutputEncoding = [System.Text.UTF8Encoding]::new($false)

$repoRoot = Split-Path -Parent $PSScriptRoot
$col = Join-Path $env:USERPROFILE ".gemini\config\plugins\task-eta\bin\eta-collector.exe"
$mcp = Join-Path $env:USERPROFILE ".gemini\config\plugins\task-eta\bin\eta-mcp-server.exe"
$realMlModel = Join-Path $env:USERPROFILE ".gemini\antigravity\plugin_data\task-eta\history\ml_model.json"
$outJson = Join-Path $repoRoot "reports\supervised-live-test.json"

if (-not (Test-Path $realMlModel)) {
    & (Join-Path $repoRoot "scripts\train-supervised-model.ps1") | Out-Null
}

# Create two parallel isolated environments with identical heavy-coding polluted EWMA:
# - Env Old (v0.3 EWMA only, no ml_model.json)
# - Env ML  (v0.4.0 Supervised pre-trained ml_model.json + online RLS)
$tmpEwmaOnly = Join-Path $env:TEMP ("eta-live-v03-" + [guid]::NewGuid().ToString("N"))
$tmpSupMl    = Join-Path $env:TEMP ("eta-live-v04-" + [guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Force -Path (Join-Path $tmpEwmaOnly "history") | Out-Null
New-Item -ItemType Directory -Force -Path (Join-Path $tmpSupMl "history") | Out-Null

# Realistic workspace EWMA after heavy C# coding turns (coding=71s, verification=92s)
$pollutedEwma = '{"cat:coding":71.3,"cat:verification":92.7,"cat:research":28.0,"cat:content":22.0,"cat:deployment":34.0,"turn_code_build:gemini-4-carbon-high":168.0,"turn_qa_plan:gemini-4-carbon-high":56.0,"turn_inspect_audit:gemini-4-carbon-high":64.0}'
[System.IO.File]::WriteAllText((Join-Path $tmpEwmaOnly "history\ewma.json"), $pollutedEwma, (New-Object System.Text.UTF8Encoding($false)))
[System.IO.File]::WriteAllText((Join-Path $tmpSupMl "history\ewma.json"), $pollutedEwma, (New-Object System.Text.UTF8Encoding($false)))
Copy-Item -Force $realMlModel (Join-Path $tmpSupMl "history\ml_model.json")

function Send-HookEnv([string]$dataDir, [hashtable]$obj) {
    $env:PLUGIN_DATA = $dataDir
    ($obj | ConvertTo-Json -Depth 8 -Compress) | & $col | Out-Null
}

function Poll-Env([string]$dataDir, [string]$cid) {
    $req = (@{
        jsonrpc = "2.0"; id = 1; method = "tools/call"
        params = @{ name = "eta_get_live_state"; arguments = @{ conversationId = $cid } }
    } | ConvertTo-Json -Depth 5 -Compress)
    $raw = $req | & $mcp --data-dir $dataDir --plugin-root $repoRoot
    return ($raw | ConvertFrom-Json).result.structuredContent
}

try {
    # =========================================================================
    # TEST 1: Cross-Domain Worksheet/PDF 4-Step Mission (16s real wall-clock, 1Hz live polling)
    # Prompt & steps in ASCII/Unicode escapes so Windows PowerShell 5.1 encoding is 100% lossless!
    # =========================================================================
    Write-Host "Running Test 1 (16s real wall-clock): 4-Step English Grammar PDF Mission in Coding-Polluted Workspace..."
    $cidDoc = "live-doc-pdf-16s"
    # "生成三年级英语语法专题练习题与PDF文档"
    $promptDoc = "`u{751F}`u{6210}`u{4E09}`u{5E74}`u{7EA7}`u{82F1}`u{8BED}`u{8BED}`u{6CD5}`u{4E13}`u{9898}`u{7EC3}`u{4E60}`u{9898}`u{4E0E}PDF`u{6587}`u{6863}"
    $docSteps = @(
        "`u{68B3}`u{7406}`u{4E09}`u{5E74}`u{7EA7}`u{8BED}`u{6CD5}`u{4E13}`u{9898}`u{77E5}`u{8BC6}`u{70B9}", # 梳理三年级语法专题知识点 (content)
        "`u{7F16}`u{5199}`u{8BED}`u{6CD5}`u{7EC3}`u{4E60}`u{9898}`u{4E0E}`u{89E3}`u{6790}`u{6587}`u{6863}", # 编写语法练习题与解析文档 (content)
        "`u{6392}`u{7248}`u{5BFC}`u{51FA}PDF`u{8BD5}`u{5377}`u{6587}`u{6863}",                               # 排版导出PDF试卷文档 (content)
        "`u{68C0}`u{67E5}`u{7B54}`u{6848}`u{4E0E}`u{6C47}`u{603B}`u{8F93}`u{51FA}"                           # 检查答案与汇总输出 (verification/default)
    )
    # Seed prior light conversation history (prevMission = 22s)
    foreach ($dir in @($tmpEwmaOnly, $tmpSupMl)) {
        Send-HookEnv $dir @{ conversationId=$cidDoc; hookEventName="SessionStart"; modelName="gemini-4-carbon-high"; lastUserInput="hi" }
        $stPath = Join-Path $dir "state\$cidDoc.json"
        $stObj = (Get-Content $stPath -Raw -Encoding UTF8) | ConvertFrom-Json
        $stObj | Add-Member -NotePropertyName "convEwmaSec" -NotePropertyValue 22.0 -Force
        $stObj | Add-Member -NotePropertyName "cumulativeSessionSteps" -NotePropertyValue 6 -Force
        $stObj.invocationCount = 1
        [System.IO.File]::WriteAllText($stPath, ($stObj | ConvertTo-Json -Depth 8 -Compress), (New-Object System.Text.UTF8Encoding($false)))
    }

    $sched1 = @(0, 4, 9, 13)
    $curIdx1 = -1
    $curveDoc = @()
    $sw1 = [System.Diagnostics.Stopwatch]::StartNew()
    foreach ($dir in @($tmpEwmaOnly, $tmpSupMl)) {
        Send-HookEnv $dir @{ conversationId=$cidDoc; hookEventName="PreInvocation"; invocationNum=0; modelName="gemini-4-carbon-high"; lastUserInput=$promptDoc }
    }

    for ($sec = 1; $sec -le 15; $sec++) {
        for ($k = 0; $k -lt 4; $k++) {
            if ($sec -ge $sched1[$k] -and $curIdx1 -lt $k) {
                $curIdx1 = $k
                $arr = @()
                for ($j = 0; $j -lt 4; $j++) {
                    $stV = if ($j -lt $k) { "done" } elseif ($j -eq $k) { "in_progress" } else { "pending" }
                    $arr += @{ title = $docSteps[$j]; status = $stV }
                }
                foreach ($dir in @($tmpEwmaOnly, $tmpSupMl)) {
                    Send-HookEnv $dir @{ conversationId=$cidDoc; hookEventName="PreToolUse"; modelName="gemini-4-carbon-high"; toolCall=@{ id="d-$k"; name="update_steps"; args=@{ steps=$arr } } }
                    Send-HookEnv $dir @{ conversationId=$cidDoc; hookEventName="PostToolUse"; modelName="gemini-4-carbon-high"; toolCall=@{ id="d-$k"; name="update_steps"; args=@{ steps=$arr } } }
                    Send-HookEnv $dir @{ conversationId=$cidDoc; hookEventName="PreInvocation"; invocationNum=($k+1); modelName="gemini-4-carbon-high" }
                }
            }
        }
        while ($sw1.Elapsed.TotalSeconds -lt $sec) { Start-Sleep -Milliseconds 40 }
        $sOld = Poll-Env $tmpEwmaOnly $cidDoc
        $sMl  = Poll-Env $tmpSupMl $cidDoc
        $curveDoc += @{
            wallSec = [math]::Round($sw1.Elapsed.TotalSeconds, 2)
            ewmaPredTotal = [int]$sOld.eta.totalPointSec
            ewmaPct       = [int]$sOld.eta.progressPercent
            mlPredTotal   = [int]$sMl.eta.totalPointSec
            mlPct         = [int]$sMl.eta.progressPercent
            mlFactors     = ($sMl.eta.mlTopFactors -join " | ")
        }
    }
    while ($sw1.Elapsed.TotalSeconds -lt 16.0) { Start-Sleep -Milliseconds 40 }
    $doneDoc = @(); foreach ($t in $docSteps) { $doneDoc += @{ title=$t; status="done" } }
    foreach ($dir in @($tmpEwmaOnly, $tmpSupMl)) {
        Send-HookEnv $dir @{ conversationId=$cidDoc; hookEventName="PostToolUse"; modelName="gemini-4-carbon-high"; toolCall=@{ id="d-end"; name="update_steps"; args=@{ steps=$doneDoc } } }
        Send-HookEnv $dir @{ conversationId=$cidDoc; hookEventName="Stop"; fullyIdle=$true; terminationReason="NO_TOOL_CALL"; modelName="gemini-4-carbon-high" }
    }
    $sw1.Stop()
    $actualDocSec = [math]::Round($sw1.Elapsed.TotalSeconds, 2)

    # =========================================================================
    # TEST 2: Mid-Mission Dynamic Remaining-Time Adaptation (18s real wall-clock: Code Edit -> Build Verify -> Wrap-Up!)
    # =========================================================================
    Write-Host "Running Test 2 (18s real wall-clock): Unstructured Code Edit -> Verify Pass -> Wrap-Up Dynamic Curve..."
    $cidDyn = "live-dyn-code-18s"
    $promptDyn = "Fix bug in collector and run build test"
    foreach ($dir in @($tmpEwmaOnly, $tmpSupMl)) {
        Send-HookEnv $dir @{ conversationId=$cidDyn; hookEventName="SessionStart"; modelName="gemini-4-carbon-high"; lastUserInput="prev" }
        $stPath = Join-Path $dir "state\$cidDyn.json"
        $stObj = (Get-Content $stPath -Raw -Encoding UTF8) | ConvertFrom-Json
        $stObj | Add-Member -NotePropertyName "convEwmaSec" -NotePropertyValue 24.0 -Force
        $stObj.invocationCount = 1
        [System.IO.File]::WriteAllText($stPath, ($stObj | ConvertTo-Json -Depth 8 -Compress), (New-Object System.Text.UTF8Encoding($false)))
        Send-HookEnv $dir @{ conversationId=$cidDyn; hookEventName="PreInvocation"; invocationNum=0; modelName="gemini-4-carbon-high"; lastUserInput=$promptDyn }
    }

    $curveDyn = @()
    $sw2 = [System.Diagnostics.Stopwatch]::StartNew()
    for ($sec = 1; $sec -le 17; $sec++) {
        if ($sec -eq 4) {
            foreach ($dir in @($tmpEwmaOnly, $tmpSupMl)) {
                Send-HookEnv $dir @{ conversationId=$cidDyn; hookEventName="PreToolUse"; modelName="gemini-4-carbon-high"; toolCall=@{ id="e1"; name="edit_file"; args=@{} } }
                Send-HookEnv $dir @{ conversationId=$cidDyn; hookEventName="PostToolUse"; modelName="gemini-4-carbon-high"; toolCall=@{ id="e1"; name="edit_file"; args=@{} } }
                Send-HookEnv $dir @{ conversationId=$cidDyn; hookEventName="PreInvocation"; invocationNum=1; modelName="gemini-4-carbon-high" }
            }
        }
        if ($sec -eq 12) {
            # Verification command succeeds after edit -> triggers Model C verified_wrapup (-0.361 log weight)!
            foreach ($dir in @($tmpEwmaOnly, $tmpSupMl)) {
                Send-HookEnv $dir @{ conversationId=$cidDyn; hookEventName="PreToolUse"; modelName="gemini-4-carbon-high"; toolCall=@{ id="c1"; name="run_command"; args=@{ CommandLine="csc.exe" } } }
                Send-HookEnv $dir @{ conversationId=$cidDyn; hookEventName="PostToolUse"; modelName="gemini-4-carbon-high"; toolCall=@{ id="c1"; name="run_command"; args=@{ CommandLine="csc.exe" } } }
                Send-HookEnv $dir @{ conversationId=$cidDyn; hookEventName="PreInvocation"; invocationNum=2; modelName="gemini-4-carbon-high" }
            }
        }
        while ($sw2.Elapsed.TotalSeconds -lt $sec) { Start-Sleep -Milliseconds 40 }
        $sOld2 = Poll-Env $tmpEwmaOnly $cidDyn
        $sMl2  = Poll-Env $tmpSupMl $cidDyn
        $curveDyn += @{
            wallSec = [math]::Round($sw2.Elapsed.TotalSeconds, 2)
            ewmaRem = [int]$sOld2.eta.etaPointSec
            ewmaPct = [int]$sOld2.eta.progressPercent
            mlRem   = [int]$sMl2.eta.etaPointSec
            mlPct   = [int]$sMl2.eta.progressPercent
        }
    }
    while ($sw2.Elapsed.TotalSeconds -lt 18.0) { Start-Sleep -Milliseconds 40 }
    foreach ($dir in @($tmpEwmaOnly, $tmpSupMl)) {
        Send-HookEnv $dir @{ conversationId=$cidDyn; hookEventName="PostInvocation"; invocationNum=2; modelName="gemini-4-carbon-high" }
        Send-HookEnv $dir @{ conversationId=$cidDyn; hookEventName="Stop"; fullyIdle=$true; terminationReason="NO_TOOL_CALL"; modelName="gemini-4-carbon-high" }
    }
    $sw2.Stop()
    $actualDynSec = [math]::Round($sw2.Elapsed.TotalSeconds, 2)

    # =========================================================================
    # TEST 3: Online RLS Self-Learning Convergence Across 4 Consecutive Runs (Target ~25s workload)
    # =========================================================================
    Write-Host "Running Test 3: Online RLS Incremental Convergence Across 4 Consecutive Runs..."
    $rlsHistory = @()
    $cidRls = "live-rls-adapt"
    Send-HookEnv $tmpSupMl @{ conversationId=$cidRls; hookEventName="SessionStart"; modelName="gemini-4-carbon-high"; lastUserInput="init" }

    for ($ep = 1; $ep -le 4; $ep++) {
        $pRls = "Custom CAD batch export workflow episode $ep"
        Send-HookEnv $tmpSupMl @{ conversationId=$cidRls; hookEventName="PreInvocation"; invocationNum=0; modelName="gemini-4-carbon-high"; lastUserInput=$pRls }
        $stStart = Poll-Env $tmpSupMl $cidRls
        $predAtStart = [int]$stStart.eta.totalPointSec

        # Simulate exact 25s active elapsed completion via state timestamp backdating so Test 3 runs in <0.5s!
        $stFile = Join-Path $tmpSupMl "state\$cidRls.json"
        $rawSt = (Get-Content $stFile -Raw -Encoding UTF8) | ConvertFrom-Json
        $rawSt.activeElapsedMs = 25000
        $rawSt.updatedAtMs = [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds()
        [System.IO.File]::WriteAllText($stFile, ($rawSt | ConvertTo-Json -Depth 8 -Compress), (New-Object System.Text.UTF8Encoding($false)))

        Send-HookEnv $tmpSupMl @{ conversationId=$cidRls; hookEventName="Stop"; fullyIdle=$true; terminationReason="NO_TOOL_CALL"; modelName="gemini-4-carbon-high" }
        $stAfter = Poll-Env $tmpSupMl $cidRls
        $rlsHistory += @{
            episode = $ep
            predictedInitialSec = $predAtStart
            actualSec = 25
            absErrorSec = [math]::Abs($predAtStart - 25)
            onlineUpdates = [int]$stAfter._mlSummary.onlineUpdatesCount
        }
    }

    # Compute Summary Metrics
    function Calc-PctRmse($arr, $field, $tot) {
        $sq = 0.0
        foreach ($p in $arr) {
            $trueP = ($p.wallSec / $tot) * 100.0
            $d = [double]$p[$field] - $trueP
            $sq += ($d * $d)
        }
        return [math]::Round([math]::Sqrt($sq / $arr.Count), 2)
    }

    $docEwmaMid = $curveDoc[7].ewmaPredTotal
    $docMlMid   = $curveDoc[7].mlPredTotal
    $docEwmaRmse = Calc-PctRmse $curveDoc "ewmaPct" $actualDocSec
    $docMlRmse   = Calc-PctRmse $curveDoc "mlPct" $actualDocSec

    # Remaining time MAE across the post-verify wrap-up window (t=12s..17s, true remaining = 6s..1s)
    $wrapEwmaErr = 0.0; $wrapMlErr = 0.0; $wrapCnt = 0
    for ($i = 11; $i -lt $curveDyn.Count; $i++) {
        $trueRem = [math]::Max(0.0, $actualDynSec - $curveDyn[$i].wallSec)
        $wrapEwmaErr += [math]::Abs($curveDyn[$i].ewmaRem - $trueRem)
        $wrapMlErr   += [math]::Abs($curveDyn[$i].mlRem - $trueRem)
        $wrapCnt++
    }
    $wrapEwmaMae = [math]::Round($wrapEwmaErr / $wrapCnt, 1)
    $wrapMlMae   = [math]::Round($wrapMlErr / $wrapCnt, 1)

    $resultObj = @{
        generatedAt = (Get-Date).ToString("yyyy-MM-dd HH:mm:ss")
        test1_docPdf = @{
            actualSec = $actualDocSec
            ewmaMidPredSec = $docEwmaMid
            mlMidPredSec = $docMlMid
            ewmaPctRmse = $docEwmaRmse
            mlPctRmse = $docMlRmse
            mlTopFactorsSample = $curveDoc[7].mlFactors
            curve = $curveDoc
        }
        test2_dynamicWrapup = @{
            actualSec = $actualDynSec
            postVerifyEwmaRemMaeSec = $wrapEwmaMae
            postVerifyMlRemMaeSec = $wrapMlMae
            ewmaPctRmse = (Calc-PctRmse $curveDyn "ewmaPct" $actualDynSec)
            mlPctRmse = (Calc-PctRmse $curveDyn "mlPct" $actualDynSec)
            curve = $curveDyn
        }
        test3_onlineRls = $rlsHistory
    }
    [System.IO.File]::WriteAllText($outJson, ($resultObj | ConvertTo-Json -Depth 8), (New-Object System.Text.UTF8Encoding($false)))

    Write-Host ""
    Write-Host "=== LIVE v0.4.0 SUPERVISED ML HEAD-TO-HEAD RESULTS ==="
    Write-Host "Test 1 (16s English PDF in Heavy-Code Workspace): v0.3 Pred=${docEwmaMid}s (RMSE=${docEwmaRmse}%) -> v0.4 ML Pred=${docMlMid}s (RMSE=${docMlRmse}%)"
    Write-Host "       ML Active Factors: $($curveDoc[7].mlFactors)"
    Write-Host "Test 2 (18s Edit->Verify->WrapUp Remaining MAE) : v0.3 Rem MAE=${wrapEwmaMae}s (RMSE=$($resultObj.test2_dynamicWrapup.ewmaPctRmse)%) -> v0.4 Model C Rem MAE=${wrapMlMae}s (RMSE=$($resultObj.test2_dynamicWrapup.mlPctRmse)%)"
    Write-Host "Test 3 (Online RLS Adaptation to 25s Workflow)  : Ep1=$($rlsHistory[0].predictedInitialSec)s -> Ep2=$($rlsHistory[1].predictedInitialSec)s -> Ep3=$($rlsHistory[2].predictedInitialSec)s -> Ep4=$($rlsHistory[3].predictedInitialSec)s (Actual=25s)"
}
finally {
    Remove-Item -Recurse -Force $tmpEwmaOnly -ErrorAction SilentlyContinue
    Remove-Item -Recurse -Force $tmpSupMl -ErrorAction SilentlyContinue
}
