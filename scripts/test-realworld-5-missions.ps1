$ErrorActionPreference = "Stop"
[Console]::InputEncoding = [System.Text.UTF8Encoding]::new($false)
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
$OutputEncoding = [System.Text.UTF8Encoding]::new($false)

$PluginRoot = Split-Path -Parent $PSScriptRoot
$Collector = Join-Path $PluginRoot "bin\eta-collector.exe"
$Server = Join-Path $PluginRoot "bin\eta-mcp-server.exe"

$TempData = Join-Path $env:TEMP ("task-eta-real5-" + [guid]::NewGuid().ToString("N").Substring(0, 8))
New-Item -ItemType Directory -Force -Path (Join-Path $TempData "history") | Out-Null
New-Item -ItemType Directory -Force -Path (Join-Path $TempData "state") | Out-Null

$LiveHist = Join-Path $env:USERPROFILE ".gemini\antigravity\plugin_data\task-eta\history"
if (Test-Path (Join-Path $LiveHist "ml_model.json")) { Copy-Item (Join-Path $LiveHist "ml_model.json") (Join-Path $TempData "history\ml_model.json") -Force }
if (Test-Path (Join-Path $LiveHist "ewma.json")) { Copy-Item (Join-Path $LiveHist "ewma.json") (Join-Path $TempData "history\ewma.json") -Force }
$env:PLUGIN_DATA = $TempData

function Invoke-Hook([string]$json) {
    $out = $json | & $Collector
    if ($LASTEXITCODE -ne 0) { throw "Collector failed" }
    return $out
}
function Get-Live([string]$cid) {
    $req = '{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"eta_get_live_state","arguments":{"conversationId":"' + $cid + '"}}}'
    return ((($req | & $Server) | ConvertFrom-Json).result.structuredContent)
}
function Calc-Acc([double]$pred, [double]$act) {
    return [math]::Round(([math]::Min($pred, $act) / [math]::Max($pred, $act)) * 100.0, 1)
}

# 1. NUC SSH Remote Archaeology ("帮我再连接一下那个nuc 找一找 之前有没有一个根据动捕数据 然后用飞机遥控进行控制的脚本 应该不是最近 大概一两个月前了")
$pNuc = "\u5e2e\u6211\u518d\u8fde\u63a5\u4e00\u4e0b\u90a3\u4e2anuc \u627e\u4e00\u627e \u4e4b\u524d\u6709\u6ca1\u6709\u4e00\u4e2a\u6839\u636e\u52a8\u6355\u6570\u636e \u7136\u540e\u7528\u98de\u673a\u9065\u63a7\u8fdb\u884c\u63a7\u5236\u7684\u811a\u672c \u5e94\u8be5\u4e0d\u662f\u6700\u8fd1 \u5927\u6982\u4e00\u4e24\u4e2a\u6708\u524d\u4e86"
Invoke-Hook ('{"hookEventName":"PreInvocation","conversationId":"m1-nuc","modelName":"gemini-4-carbon-high","invocationNum":0,"lastUserInput":"' + $pNuc + '"}') | Out-Null
$sNuc0 = Get-Live "m1-nuc"
$nucMid = ($sNuc0.initialTotalMinSec + $sNuc0.initialTotalMaxSec) / 2.0
Write-Host ("[Case 1: NUC SSH Archaeology (Actual ~300s)] Old=90s (30.0%) -> New=" + $sNuc0.initialTotalMinSec + "s-" + $sNuc0.initialTotalMaxSec + "s (Mid=" + $nucMid + "s, Acc=" + (Calc-Acc $nucMid 300) + "%) | Arch=" + $sNuc0.taskArchetype)
if ($sNuc0.taskArchetype -ne "remote_sys_ops" -or $nucMid -lt 200) { throw "Case 1 failed: expected remote_sys_ops >= 200s" }

# Simulate 108s elapsed + 3 consecutive grep/SSH errors at 137s: verify NO backward % drop and confidence == low!
$nucPath = Join-Path $TempData "state\m1-nuc.json"
$nucSt = Get-Content $nucPath -Raw -Encoding UTF8 | ConvertFrom-Json
$nucSt.updatedAtMs = [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds() - 108000
$nucSt.currentInvocationStartMs = $nucSt.updatedAtMs
[System.IO.File]::WriteAllText($nucPath, ($nucSt | ConvertTo-Json -Depth 10 -Compress), (New-Object System.Text.UTF8Encoding($false)))
Invoke-Hook '{"hookEventName":"PreToolUse","conversationId":"m1-nuc","modelName":"gemini-4-carbon-high","invocationNum":2,"toolCall":{"id":"c1","name":"run_command","args":{"CommandLine":"ssh nuc ls"}}}' | Out-Null
Invoke-Hook '{"hookEventName":"PostToolUse","conversationId":"m1-nuc","modelName":"gemini-4-carbon-high","invocationNum":2,"toolCall":{"id":"c1","name":"run_command","args":{"CommandLine":"ssh nuc ls"}}}' | Out-Null
$sNuc108 = Get-Live "m1-nuc"
$pctBeforeErr = [int]$sNuc108.eta.progressPercent

# Now 3 consecutive command errors + 29s thinking
$nucSt = Get-Content $nucPath -Raw -Encoding UTF8 | ConvertFrom-Json
$nucSt.updatedAtMs = [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds() - 29000
$nucSt.currentInvocationStartMs = $nucSt.updatedAtMs
[System.IO.File]::WriteAllText($nucPath, ($nucSt | ConvertTo-Json -Depth 10 -Compress), (New-Object System.Text.UTF8Encoding($false)))
for ($e = 1; $e -le 3; $e++) {
    Invoke-Hook ('{"hookEventName":"PreToolUse","conversationId":"m1-nuc","modelName":"gemini-4-carbon-high","invocationNum":3,"toolCall":{"id":"e' + $e + '","name":"run_command","args":{"CommandLine":"ssh nuc grep mocap"}}}') | Out-Null
    Invoke-Hook ('{"hookEventName":"PostToolUse","conversationId":"m1-nuc","modelName":"gemini-4-carbon-high","invocationNum":3,"error":"exit code 1","toolCall":{"id":"e' + $e + '","name":"run_command","args":{"CommandLine":"ssh nuc grep mocap"}}}') | Out-Null
}
$sNucErr = Get-Live "m1-nuc"
Write-Host ("  -> After 3 SSH grep errors at 137s: Pct " + $pctBeforeErr + "% -> " + $sNucErr.eta.progressPercent + "% | TotalEst=" + $sNucErr.eta.totalPointSec + "s | Conf=" + $sNucErr.eta.confidence + " | Phase=" + $sNucErr.eta.phaseLabel)
if ($sNucErr.eta.progressPercent -lt $pctBeforeErr) { throw "Backward progress drop during retrying!" }
if ($sNucErr.eta.confidence -ne "low") { throw ("Expected low confidence during retrying, got " + $sNucErr.eta.confidence) }

# 2. Appraisal Opinion Generation ("帮我给他生成一下考核意见") - Actual 185s
$pAppraisal = "\u5e2e\u6211\u7ed9\u4ed6\u751f\u6210\u4e00\u4e0b\u8003\u6838\u610f\u89c1"
Invoke-Hook ('{"hookEventName":"PreInvocation","conversationId":"m2-appraisal","modelName":"gemini-4-carbon-high","invocationNum":0,"lastUserInput":"' + $pAppraisal + '"}') | Out-Null
$sApp = Get-Live "m2-appraisal"
$appMid = ($sApp.initialTotalMinSec + $sApp.initialTotalMaxSec) / 2.0
Write-Host ("[Case 2: Appraisal Opinion (Actual 185s)] Old=59s (31.9%) -> New=" + $sApp.initialTotalMinSec + "s-" + $sApp.initialTotalMaxSec + "s (Mid=" + $appMid + "s, Acc=" + (Calc-Acc $appMid 185) + "%) | Arch=" + $sApp.taskArchetype)
if ($appMid -lt 130) { throw "Case 2 failed: expected >= 130s for appraisal opinion synthesis" }

# 3. Short Check-In on Carbon High ("这个呢 好像不是在这里填吧") - Actual 51s
$pShort = "\u8fd9\u4e2a\u5462 \u597d\u50cf\u4e0d\u662f\u5728\u8fd9\u91cc\u586b\u5427"
Invoke-Hook ('{"hookEventName":"PreInvocation","conversationId":"m3-short","modelName":"gemini-4-carbon-high","invocationNum":0,"lastUserInput":"' + $pShort + '"}') | Out-Null
$sShort = Get-Live "m3-short"
$shortMid = ($sShort.initialTotalMinSec + $sShort.initialTotalMaxSec) / 2.0
Write-Host ("[Case 3: Carbon High 1-Turn Q&A (Actual 51s)] Old=23.5s (46.1%) -> New=" + $sShort.initialTotalMinSec + "s-" + $sShort.initialTotalMaxSec + "s (Mid=" + $shortMid + "s, Acc=" + (Calc-Acc $shortMid 51) + "%) | Arch=" + $sShort.taskArchetype)
if ($shortMid -lt 40) { throw "Case 3 failed: Carbon High single-turn floor should be >= 40s" }

# 4. 3-Step Binary PDF Coordinate Parsing & Vector PDF Synthesis ("帮我给这个pdf填写意见并给我生成pdf版本") - Actual 486s
$pPdf = "\u5e2e\u6211\u7ed9\u8fd9\u4e2apdf\u586b\u5199\u610f\u89c1\u5e76\u7ed9\u6211\u751f\u6210pdf\u7248\u672c"
Invoke-Hook ('{"hookEventName":"PreInvocation","conversationId":"m4-pdf","modelName":"gemini-4-carbon-high","invocationNum":0,"lastUserInput":"' + $pPdf + '"}') | Out-Null
$pdfSteps = '{"hookEventName":"PreToolUse","conversationId":"m4-pdf","modelName":"gemini-4-carbon-high","invocationNum":0,"toolCall":{"id":"s1","name":"update_steps","args":{"steps":[{"title":"\u89e3\u6790\u4e24\u4efdPDF\u7ed3\u6784\u4e0e\u8bc4\u8bed\u680f\u5750\u6807","status":"in_progress"},{"title":"\u64b0\u5199\u4e24\u4efd\u8003\u6838\u8868\u5bfc\u5e08\u4e0e\u5355\u4f4d\u8bc4\u8bed","status":"pending"},{"title":"\u5408\u6210\u539f\u751f\u77e2\u91cfPDF\u5e76\u9010\u9875\u89c6\u89c9\u6821\u9a8c","status":"pending"}]}}}'
Invoke-Hook $pdfSteps | Out-Null
$sPdf0 = Get-Live "m4-pdf"
$pdfMid0 = ($sPdf0.initialTotalMinSec + $sPdf0.initialTotalMaxSec) / 2.0
Write-Host ("[Case 4: 3-Step Binary PDF Fill (Actual 486s)] Old=94.5s (19.4%) -> New Baseline=" + $sPdf0.initialTotalMinSec + "s-" + $sPdf0.initialTotalMaxSec + "s (Mid=" + $pdfMid0 + "s, t0 Acc=" + (Calc-Acc $pdfMid0 486) + "%)")
if ($pdfMid0 -lt 260) { throw ("Case 4 failed: expected binary PDF 3-step baseline >= 260s, got " + $pdfMid0) }

# Simulate mid-Step-1 overrun at 220s -> verify live velocity scales up TotalEst toward ~460-520s BEFORE Step 1 finishes!
$pdfPath = Join-Path $TempData "state\m4-pdf.json"
$pdfSt = Get-Content $pdfPath -Raw -Encoding UTF8 | ConvertFrom-Json
$pdfSt.updatedAtMs = [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds() - 220000
$pdfSt.steps[0].startedAtMs = $pdfSt.updatedAtMs
$pdfSt.currentInvocationStartMs = $pdfSt.updatedAtMs
[System.IO.File]::WriteAllText($pdfPath, ($pdfSt | ConvertTo-Json -Depth 10 -Compress), (New-Object System.Text.UTF8Encoding($false)))
Invoke-Hook '{"hookEventName":"PreToolUse","conversationId":"m4-pdf","modelName":"gemini-4-carbon-high","invocationNum":4,"toolCall":{"id":"r2","name":"read_file","args":{"Path":"page1.png"}}}' | Out-Null
$sPdfMid = Get-Live "m4-pdf"
Write-Host ("  -> Mid-Step-1 at 220s: Live Velocity=" + $sPdfMid.eta.velocityFactor + "x | Live TotalEst=" + $sPdfMid.eta.totalPointSec + "s (Converged Acc vs 486s=" + (Calc-Acc $sPdfMid.eta.totalPointSec 486) + "%)")
if ($sPdfMid.eta.velocityFactor -le 1.1) { throw "Expected live in-progress step velocity > 1.1x during 220s Step-1 overrun!" }

# 5. ask_question Human Wait Exclusion (300s human think pause must add <= 2s to activeElapsedMs!)
Invoke-Hook '{"hookEventName":"PreInvocation","conversationId":"m5-ask","modelName":"gemini-4-carbon-high","invocationNum":0,"lastUserInput":"HP printer setup"}' | Out-Null
Invoke-Hook '{"hookEventName":"PreToolUse","conversationId":"m5-ask","modelName":"gemini-4-carbon-high","invocationNum":0,"toolCall":{"id":"aq1","name":"ask_question","args":{}}}' | Out-Null
$askPath = Join-Path $TempData "state\m5-ask.json"
$askSt = Get-Content $askPath -Raw -Encoding UTF8 | ConvertFrom-Json
$askSt.updatedAtMs = [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds() - 300000
$askSt.currentToolStartMs = $askSt.updatedAtMs
[System.IO.File]::WriteAllText($askPath, ($askSt | ConvertTo-Json -Depth 10 -Compress), (New-Object System.Text.UTF8Encoding($false)))
$sAskPaused = Get-Live "m5-ask"
Invoke-Hook '{"hookEventName":"PostToolUse","conversationId":"m5-ask","modelName":"gemini-4-carbon-high","invocationNum":0,"toolCall":{"id":"aq1","name":"ask_question","args":{}}}' | Out-Null
$sAskAfter = Get-Live "m5-ask"
Write-Host ("[Case 5: 300s ask_question Human Wait] PausedStatus=" + $sAskPaused.status + " | ElapsedAfter300sWait=" + $sAskAfter.eta.elapsedSec + "s (Old=300s, Expected <= 2s!)")
if ($sAskAfter.eta.elapsedSec -gt 3) { throw ("Human wait time leaked into activeElapsedMs: " + $sAskAfter.eta.elapsedSec + "s") }

Remove-Item -Recurse -Force $TempData -ErrorAction SilentlyContinue
Write-Host "ALL 5 REAL-WORLD FAILURE CASES VERIFIED & CALIBRATED!"
