$ErrorActionPreference = "Stop"
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

$repoRoot = Split-Path -Parent $PSScriptRoot
$collectorExe = Join-Path $repoRoot "bin\eta-collector.exe"
$serverExe = Join-Path $repoRoot "bin\eta-mcp-server.exe"
$collectorPy = Join-Path $repoRoot "src\collector\collector.py"
$serverPy = Join-Path $repoRoot "src\server\eta_mcp_server.py"

$pythonExe = "python"
foreach ($candPy in @("D:\soft_exe\Aconda\python.exe", "$env:LOCALAPPDATA\Programs\Python\Python312\python.exe", "$env:LOCALAPPDATA\Programs\Python\Python311\python.exe", "C:\Python312\python.exe")) {
    if (Test-Path $candPy) { $pythonExe = $candPy; break }
}

if (-not (Test-Path $collectorExe) -or -not (Test-Path $serverExe)) {
    throw "Binaries missing. Run scripts\build-windows.ps1 first."
}

Add-Type -AssemblyName System.Web.Extensions
$jsonSer = New-Object System.Web.Script.Serialization.JavaScriptSerializer
$jsonSer.MaxJsonLength = 33554432

function Assert-True([bool]$cond, [string]$msg) {
    if (-not $cond) {
        throw "ASSERTION FAILED: $msg"
    }
    Write-Host "  [PASS] $msg" -ForegroundColor Green
}

function Invoke-CollectorHook([string]$runner, [string]$dataDir, [string]$agySummaryDir, [hashtable]$payloadObj, [hashtable]$extraEnv = @{}) {
    $jsonIn = $payloadObj | ConvertTo-Json -Compress -Depth 10
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    if ($runner -eq "csharp") {
        $psi.FileName = $collectorExe
    } else {
        $psi.FileName = $pythonExe
        $psi.Arguments = "`"$collectorPy`""
    }
    $psi.UseShellExecute = $false
    $psi.RedirectStandardInput = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.StandardOutputEncoding = [System.Text.Encoding]::UTF8
    $psi.EnvironmentVariables["PLUGIN_DATA"] = $dataDir
    $psi.EnvironmentVariables["AGY_SUMMARY_DIR"] = $agySummaryDir
    $psi.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8"
    foreach ($k in $extraEnv.Keys) {
        $psi.EnvironmentVariables[$k] = [string]$extraEnv[$k]
    }

    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $p = [System.Diagnostics.Process]::Start($psi)
    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    $inBytes = $utf8NoBom.GetBytes($jsonIn)
    $p.StandardInput.BaseStream.Write($inBytes, 0, $inBytes.Length)
    $p.StandardInput.Close()
    $outText = $p.StandardOutput.ReadToEnd().Trim()
    $errText = $p.StandardError.ReadToEnd().Trim()
    $p.WaitForExit()
    $sw.Stop()
    if ($p.ExitCode -ne 0) {
        throw "Collector ($runner) exited $($p.ExitCode): $errText"
    }
    return @{
        Stdout = $outText
        ElapsedMs = $sw.Elapsed.TotalMilliseconds
    }
}

function Invoke-ServerLiveState([string]$runner, [string]$dataDir, [string]$agySummaryDir, [string]$convId) {
    $req = @{
        jsonrpc = "2.0"
        id = 1
        method = "tools/call"
        params = @{
            name = "eta_get_live_state"
            arguments = @{ conversationId = $convId }
        }
    }
    $jsonLine = ($req | ConvertTo-Json -Compress -Depth 10) + "`n"
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    if ($runner -eq "csharp") {
        $psi.FileName = $serverExe
        $psi.Arguments = "--plugin-root `"$repoRoot`" --data-dir `"$dataDir`""
    } else {
        $psi.FileName = $pythonExe
        $psi.Arguments = "`"$serverPy`" --plugin-root `"$repoRoot`" --data-dir `"$dataDir`""
    }
    $psi.UseShellExecute = $false
    $psi.RedirectStandardInput = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.StandardOutputEncoding = [System.Text.Encoding]::UTF8
    $psi.EnvironmentVariables["PLUGIN_DATA"] = $dataDir
    $psi.EnvironmentVariables["AGY_SUMMARY_DIR"] = $agySummaryDir
    $psi.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8"

    $p = [System.Diagnostics.Process]::Start($psi)
    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    $bytes = $utf8NoBom.GetBytes($jsonLine)
    $p.StandardInput.BaseStream.Write($bytes, 0, $bytes.Length)
    $p.StandardInput.Close()
    $respLine = $p.StandardOutput.ReadLine()
    $p.WaitForExit()
    $parsed = $jsonSer.DeserializeObject($respLine)
    return $parsed["result"]["structuredContent"]
}

function Read-StateJson([string]$dataDir, [string]$convId) {
    $p = Join-Path $dataDir "state\$convId.json"
    $raw = [System.IO.File]::ReadAllText($p, [System.Text.Encoding]::UTF8)
    return $jsonSer.DeserializeObject($raw)
}

function Write-StateJson([string]$dataDir, [string]$convId, $obj) {
    $p = Join-Path $dataDir "state\$convId.json"
    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    [System.IO.File]::WriteAllText($p, $jsonSer.Serialize($obj), $utf8NoBom)
}

$tmpBase = Join-Path ([System.IO.Path]::GetTempPath()) ("agy_eta_v2_p0_" + [Guid]::NewGuid().ToString("N").Substring(0, 8))
New-Item -ItemType Directory -Force -Path $tmpBase | Out-Null

try {
    foreach ($runner in @("csharp", "python")) {
        Write-Host "`n==========================================================" -ForegroundColor Cyan
        Write-Host "Running P0 Isolation & Semantic Parity Suite [$runner]" -ForegroundColor Cyan
        Write-Host "==========================================================" -ForegroundColor Cyan

        $dataDir = Join-Path $tmpBase "data_$runner"
        $agyDir = Join-Path $tmpBase "agy_$runner"
        New-Item -ItemType Directory -Force -Path $dataDir, $agyDir | Out-Null

        # ------------------------------------------------------------------
        # Case 1: New task + NotificationTimeoutSeconds = 180 -> 0 target!
        # ------------------------------------------------------------------
        $r1 = Invoke-CollectorHook $runner $dataDir $agyDir @{
            hookEventName = "PreInvocation"; conversationId = "c1"; invocationNum = 0;
            modelName = "gemini-4-carbon-high"; lastUserInput = ([Regex]::Unescape("\u5e2e\u6211\u68c0\u67e5\u7f16\u8bd1\u72b6\u6001"))
        }
        Assert-True ($r1.Stdout -eq "{}") "[$runner] Case 1a: Default PreInvocation returns {} (zero prompt/markdown injection)"

        $null = Invoke-CollectorHook $runner $dataDir $agyDir @{
            hookEventName = "PreToolUse"; conversationId = "c1"; modelName = "gemini-4-carbon-high";
            toolCall = @{ id = "tc1"; name = "run_command"; args = @{ CommandLine = "dotnet --info"; NotificationTimeoutSeconds = 180 } }
        }
        $st1 = Read-StateJson $dataDir "c1"
        Assert-True ([int]$st1["explicitTargetSec"] -eq 0) "[$runner] Case 1b: NotificationTimeoutSeconds=180 produces explicitTargetSec=0 (not 180s)"
        Assert-True (-not [bool]$st1["launchedBackgroundJob"]) "[$runner] Case 1c: NotificationTimeoutSeconds=180 does NOT flag launchedBackgroundJob"

        # ------------------------------------------------------------------
        # Case 2: Exact 29,656.5s (8.2h) bug reproduction scenario eliminated!
        # Unfinished 2-step checklist from 29,183s ago + new prompt + NotificationTimeoutSeconds=180
        # ------------------------------------------------------------------
        $null = Invoke-CollectorHook $runner $dataDir $agyDir @{
            hookEventName = "PreInvocation"; conversationId = "c2_8h"; invocationNum = 0;
            modelName = "gemini-4-carbon-high"; lastUserInput = "old task"
        }
        $null = Invoke-CollectorHook $runner $dataDir $agyDir @{
            hookEventName = "PreToolUse"; conversationId = "c2_8h"; modelName = "gemini-4-carbon-high";
            toolCall = @{
                id = "st_old"; name = "update_steps";
                args = @{ steps = @( @{ title = "Step A"; status = "done" }, @{ title = "Step B"; status = "pending" } ) }
            }
        }
        $null = Invoke-CollectorHook $runner $dataDir $agyDir @{
            hookEventName = "Stop"; conversationId = "c2_8h"; terminationReason = "NO_TOOL_CALL"; fullyIdle = $true
        }
        $st2Old = Read-StateJson $dataDir "c2_8h"
        Assert-True ($st2Old["status"] -eq "paused_unfinished") "[$runner] Case 2a: Pre-condition status is paused_unfinished"
        $nowMs = [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds()
        $st2Old["missionStartedAtMs"] = $nowMs - 29183000L
        $st2Old["updatedAtMs"] = $nowMs - 29138000L
        $st2Old["activeElapsedMs"] = 45000L
        Write-StateJson $dataDir "c2_8h" $st2Old

        $null = Invoke-CollectorHook $runner $dataDir $agyDir @{
            hookEventName = "PreInvocation"; conversationId = "c2_8h"; invocationNum = 0;
            modelName = "gemini-4-carbon-high"; lastUserInput = "new build check after 8 hours"
        }
        $null = Invoke-CollectorHook $runner $dataDir $agyDir @{
            hookEventName = "PreToolUse"; conversationId = "c2_8h"; modelName = "gemini-4-carbon-high";
            toolCall = @{ id = "cmd_new"; name = "run_command"; args = @{ CommandLine = "git status"; NotificationTimeoutSeconds = 180 } }
        }
        $st2New = Read-StateJson $dataDir "c2_8h"
        Assert-True ([int]$st2New["missionGeneration"] -eq 2) "[$runner] Case 2b: Stale 8.1h unfinished mission cleanly resets to generation 2"
        Assert-True ([int]$st2New["explicitTargetSec"] -eq 0) "[$runner] Case 2c: 29,656.5s (8.2h) command_timeout bug eliminated (explicitTargetSec=0)"
        Assert-True ([int]$st2New["steps"].Count -eq 0) "[$runner] Case 2d: Stale unfinished steps cleared on new mission"
        Assert-True ([int]$st2New["eta"]["totalPointSec"] -lt 900) "[$runner] Case 2e: Total estimate is normal (<900s, got $($st2New['eta']['totalPointSec'])s)"

        # ------------------------------------------------------------------
        # Case 3 & 4: Media duration ("分析一段 15 分钟的视频") vs Sustained run ("持续监控 15 分钟")
        # ------------------------------------------------------------------
        $mediaPrompt = [Regex]::Unescape("\u5206\u6790\u4e00\u6bb5 15 \u5206\u949f\u7684\u89c6\u9891 flight.mp4 \u6392\u67e5\u6389\u5e27")
        $null = Invoke-CollectorHook $runner $dataDir $agyDir @{
            hookEventName = "PreInvocation"; conversationId = "c3_media"; invocationNum = 0;
            modelName = "gemini-4-carbon-high"; lastUserInput = $mediaPrompt
        }
        $st3 = Read-StateJson $dataDir "c3_media"
        Assert-True ([int]$st3["explicitTargetSec"] -eq 0) "[$runner] Case 3a: '分析一段 15 分钟的视频' -> explicitTargetSec=0"
        Assert-True ([int]$st3["mentionedMediaDurationSec"] -eq 900) "[$runner] Case 3b: Media duration 900s recorded separately in mentionedMediaDurationSec"

        $sustainedPrompt = [Regex]::Unescape("\u6301\u7eed\u76d1\u63a7 15 \u5206\u949f\u670d\u52a1\u72b6\u6001\uff0c\u5e76\u5bf9\u6bd4 5 \u5206\u949f\u7684\u89c6\u9891")
        $null = Invoke-CollectorHook $runner $dataDir $agyDir @{
            hookEventName = "PreInvocation"; conversationId = "c4_sustained"; invocationNum = 0;
            modelName = "gemini-4-carbon-high"; lastUserInput = $sustainedPrompt
        }
        $st4 = Read-StateJson $dataDir "c4_sustained"
        Assert-True ([int]$st4["explicitTargetSec"] -eq 900) "[$runner] Case 4: '持续监控 15 分钟' -> explicitTargetSec=900 (ignoring 5m media reference)"

        # ------------------------------------------------------------------
        # Case 5: Duplicate prompt after completion starts a brand-new mission generation!
        # ------------------------------------------------------------------
        $dupPrompt = [Regex]::Unescape("\u6d4b\u8bd5\u5f00\u59cb")
        $null = Invoke-CollectorHook $runner $dataDir $agyDir @{
            hookEventName = "PreInvocation"; conversationId = "c5_dup"; invocationNum = 0;
            modelName = "gemini-4-carbon-high"; lastUserInput = $dupPrompt
        }
        $st5a = Read-StateJson $dataDir "c5_dup"
        $st5a["activeElapsedMs"] = 42000L
        Write-StateJson $dataDir "c5_dup" $st5a
        $null = Invoke-CollectorHook $runner $dataDir $agyDir @{
            hookEventName = "Stop"; conversationId = "c5_dup"; terminationReason = "NO_TOOL_CALL"; fullyIdle = $true
        }
        $st5Done = Read-StateJson $dataDir "c5_dup"
        Assert-True ($st5Done["status"] -eq "completed" -and [int]$st5Done["eta"]["progressPercent"] -eq 100) "[$runner] Case 5a: Generation 1 completed at 100%"

        $null = Invoke-CollectorHook $runner $dataDir $agyDir @{
            hookEventName = "PreInvocation"; conversationId = "c5_dup"; invocationNum = 0;
            modelName = "gemini-4-carbon-high"; lastUserInput = $dupPrompt
        }
        $st5b = Read-StateJson $dataDir "c5_dup"
        Assert-True ([int]$st5b["missionGeneration"] -eq 2 -and [int]$st5b["activeElapsedMs"] -eq 0) "[$runner] Case 5b: Repeating identical prompt after completion starts generation 2 at 0s"

        # ------------------------------------------------------------------
        # Case 6: Overnight scheduled wakeup (8h = 28,800s) preserves mission generation!
        # ------------------------------------------------------------------
        $null = Invoke-CollectorHook $runner $dataDir $agyDir @{
            hookEventName = "PreInvocation"; conversationId = "c6_overnight"; invocationNum = 0;
            modelName = "gemini-4-carbon-high"; lastUserInput = "overnight check"
        }
        $null = Invoke-CollectorHook $runner $dataDir $agyDir @{
            hookEventName = "PreToolUse"; conversationId = "c6_overnight"; modelName = "gemini-4-carbon-high";
            toolCall = @{ id = "sch1"; name = "schedule"; args = @{ DurationSeconds = 28800; Prompt = "Wakeup" } }
        }
        $null = Invoke-CollectorHook $runner $dataDir $agyDir @{
            hookEventName = "Stop"; conversationId = "c6_overnight"; terminationReason = "NO_TOOL_CALL"; fullyIdle = $false
        }
        $st6 = Read-StateJson $dataDir "c6_overnight"
        Assert-True ($st6["status"] -eq "background_running" -and [bool]$st6["backgroundActive"]) "[$runner] Case 6a: Enters background_running on Stop(fullyIdle=false)"
        $st6["updatedAtMs"] = [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds() - 28800000L
        Write-StateJson $dataDir "c6_overnight" $st6

        $null = Invoke-CollectorHook $runner $dataDir $agyDir @{
            hookEventName = "PreInvocation"; conversationId = "c6_overnight"; invocationNum = 0;
            modelName = "gemini-4-carbon-high"; lastUserInput = "overnight check"
        }
        $st6Woke = Read-StateJson $dataDir "c6_overnight"
        Assert-True ([int]$st6Woke["missionGeneration"] -eq 1 -and [long]$st6Woke["backgroundElapsedMs"] -ge 28790000L) "[$runner] Case 6b: 8-hour overnight wakeup preserves generation 1 and tracks backgroundElapsedMs"

        # ------------------------------------------------------------------
        # Case 7: ask_question pauses active timer (300s human wait excluded!)
        # ------------------------------------------------------------------
        $null = Invoke-CollectorHook $runner $dataDir $agyDir @{
            hookEventName = "PreInvocation"; conversationId = "c7_ask"; invocationNum = 0;
            modelName = "gemini-4-carbon-high"; lastUserInput = "refactor auth"
        }
        $st7 = Read-StateJson $dataDir "c7_ask"
        $st7["activeElapsedMs"] = 20000L
        $st7["updatedAtMs"] = [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds()
        Write-StateJson $dataDir "c7_ask" $st7

        $null = Invoke-CollectorHook $runner $dataDir $agyDir @{
            hookEventName = "PreToolUse"; conversationId = "c7_ask"; modelName = "gemini-4-carbon-high";
            toolCall = @{ id = "ask1"; name = "ask_question"; args = @{ questions = @() } }
        }
        $st7Ask = Read-StateJson $dataDir "c7_ask"
        $st7Ask["updatedAtMs"] = [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds() - 300000L
        Write-StateJson $dataDir "c7_ask" $st7Ask

        $liveDuringWait = Invoke-ServerLiveState $runner $dataDir $agyDir "c7_ask"
        Assert-True ([int]$liveDuringWait["eta"]["elapsedSec"] -le 22) "[$runner] Case 7a: Live Server freezes elapsedSec during 300s ask_question wait ($($liveDuringWait['eta']['elapsedSec'])s)"

        $null = Invoke-CollectorHook $runner $dataDir $agyDir @{
            hookEventName = "PostToolUse"; conversationId = "c7_ask"; modelName = "gemini-4-carbon-high";
            toolCall = @{ id = "ask1"; name = "ask_question"; args = @{} }
        }
        $st7After = Read-StateJson $dataDir "c7_ask"
        Assert-True ([long]$st7After["activeElapsedMs"] -lt 25000L -and [long]$st7After["userWaitElapsedMs"] -ge 299000L) "[$runner] Case 7b: 300s human wait recorded in userWaitElapsedMs, excluded from activeElapsedMs"

        # ------------------------------------------------------------------
        # Case 8: >35 KB transcript.jsonl line + Cancel-then-Immediate-Restart generation safety!
        # ------------------------------------------------------------------
        $logDir8 = Join-Path $agyDir "brain\c8_cancel\.system_generated\logs"
        New-Item -ItemType Directory -Force -Path $logDir8 | Out-Null
        $tp8 = Join-Path $logDir8 "transcript.jsonl"
        $bigPad = "X" * 40000  # 40 KB single line (> 35,103 bytes!)
        $isoOld = [DateTime]::UtcNow.AddSeconds(-30).ToString("yyyy-MM-ddTHH:mm:ssZ")
        $isoNew = [DateTime]::UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ")
        $lines8 = @(
            ("{`"step_index`":10,`"type`":`"USER_INPUT`",`"status`":`"DONE`",`"created_at`":`"$isoOld`",`"content`":`"first try`"}"),
            ("{`"step_index`":11,`"type`":`"PLANNER_RESPONSE`",`"status`":`"CANCELED`",`"created_at`":`"$isoOld`",`"thinking`":`"$bigPad`"}"),
            ("{`"step_index`":12,`"type`":`"USER_INPUT`",`"status`":`"DONE`",`"created_at`":`"$isoNew`",`"content`":`"second try @file.mp4`"}")
        )
        $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
        [System.IO.File]::WriteAllLines($tp8, $lines8, $utf8NoBom)

        $null = Invoke-CollectorHook $runner $dataDir $agyDir @{
            hookEventName = "PreInvocation"; conversationId = "c8_cancel"; invocationNum = 0;
            transcriptPath = $tp8; modelName = "gemini-4-carbon-high"; lastUserInput = "second try"
        }
        $live8 = Invoke-ServerLiveState $runner $dataDir $agyDir "c8_cancel"
        Assert-True ($live8["status"] -eq "running") "[$runner] Case 8a: Restarted mission after >40KB CANCELED line stays 'running' (not killed by prior generation cancel)"
        Assert-True ([bool]$live8["hasHeavyMedia"]) "[$runner] Case 8b: >40KB byte-offset tail reader parsed cited .mp4 attachment from latest USER_INPUT"

        # Now append an active-generation CANCELED step 13 and verify Server catches it!
        [System.IO.File]::AppendAllText($tp8, "{`"step_index`":13,`"type`":`"PLANNER_RESPONSE`",`"status`":`"CANCELED`",`"created_at`":`"$isoNew`"}`n", $utf8NoBom)
        $live8Canceled = Invoke-ServerLiveState $runner $dataDir $agyDir "c8_cancel"
        Assert-True ($live8Canceled["status"] -eq "canceled") "[$runner] Case 8c: Active-generation CANCELED step immediately detected and frozen by Server"

        # ------------------------------------------------------------------
        # Case 9: Same-session 8 parallel Hook processes -> zero lost writes!
        # ------------------------------------------------------------------
        $null = Invoke-CollectorHook $runner $dataDir $agyDir @{
            hookEventName = "PreInvocation"; conversationId = "c9_par"; invocationNum = 0;
            modelName = "gemini-4-carbon-high"; lastUserInput = "parallel read fanout"
        }
        $procs = @()
        for ($idx = 1; $idx -le 8; $idx++) {
            $pJson = @{
                hookEventName = "PreToolUse"; conversationId = "c9_par"; modelName = "gemini-4-carbon-high";
                toolCall = @{ id = "par_tool_$idx"; name = "read_file"; args = @{ Path = "file_$idx.cs" } }
            } | ConvertTo-Json -Compress -Depth 10
            $psi = New-Object System.Diagnostics.ProcessStartInfo
            if ($runner -eq "csharp") { $psi.FileName = $collectorExe }
            else { $psi.FileName = $pythonExe; $psi.Arguments = "`"$collectorPy`"" }
            $psi.UseShellExecute = $false
            $psi.RedirectStandardInput = $true
            $psi.RedirectStandardOutput = $true
            $psi.RedirectStandardError = $true
            $psi.EnvironmentVariables["PLUGIN_DATA"] = $dataDir
            $psi.EnvironmentVariables["AGY_SUMMARY_DIR"] = $agyDir
            $proc = [System.Diagnostics.Process]::Start($psi)
            $b = $utf8NoBom.GetBytes($pJson)
            $proc.StandardInput.BaseStream.Write($b, 0, $b.Length)
            $proc.StandardInput.Close()
            $procs += $proc
        }
        foreach ($proc in $procs) {
            $null = $proc.StandardOutput.ReadToEnd()
            $proc.WaitForExit()
        }
        $st9 = Read-StateJson $dataDir "c9_par"
        Assert-True ([int]$st9["toolCallCount"] -eq 8 -and [int]$st9["inFlightTools"].Count -eq 8) "[$runner] Case 9: 8 simultaneous PreToolUse hooks preserved 8/8 tool calls with zero race corruption"

        # ------------------------------------------------------------------
        # Case 10: Immutable Checkpoints (t0, t15, t30, t45, first_tool; t90 = completed_early)
        # ------------------------------------------------------------------
        $null = Invoke-CollectorHook $runner $dataDir $agyDir @{
            hookEventName = "PreInvocation"; conversationId = "c10_cp"; invocationNum = 0;
            modelName = "gemini-4-carbon-high"; lastUserInput = "implement feature x"
        }
        $st10 = Read-StateJson $dataDir "c10_cp"
        $t0OrigPt = [int]$st10["frozenCheckpoints"]["t0"]["etaPointSec"]
        Assert-True ($t0OrigPt -gt 0) "[$runner] Case 10a: t0 checkpoint frozen immediately at mission start (${t0OrigPt}s)"

        # Advance active time to 20s and complete first work tool
        $st10["updatedAtMs"] = [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds() - 20000L
        Write-StateJson $dataDir "c10_cp" $st10
        $null = Invoke-CollectorHook $runner $dataDir $agyDir @{
            hookEventName = "PreToolUse"; conversationId = "c10_cp"; modelName = "gemini-4-carbon-high";
            toolCall = @{ id = "w1"; name = "edit_file"; args = @{ Path = "a.cs" } }
        }
        $null = Invoke-CollectorHook $runner $dataDir $agyDir @{
            hookEventName = "PostToolUse"; conversationId = "c10_cp"; modelName = "gemini-4-carbon-high";
            toolCall = @{ id = "w1"; name = "edit_file"; args = @{ Path = "a.cs" } }
        }
        # Jump to 55s (crossing t30 & t45 without hooks in between!) and Stop(completed)
        $st10Mid = Read-StateJson $dataDir "c10_cp"
        $st10Mid["updatedAtMs"] = [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds() - 35000L
        Write-StateJson $dataDir "c10_cp" $st10Mid
        $null = Invoke-CollectorHook $runner $dataDir $agyDir @{
            hookEventName = "Stop"; conversationId = "c10_cp"; terminationReason = "NO_TOOL_CALL"; fullyIdle = $true
        }
        $st10Done = Read-StateJson $dataDir "c10_cp"
        $fc = $st10Done["frozenCheckpoints"]
        Assert-True ([int]$fc["t0"]["etaPointSec"] -eq $t0OrigPt) "[$runner] Case 10b: t0 checkpoint was NEVER overwritten after completion"
        Assert-True ($fc["t15"]["status"] -eq "predicted" -and $fc["t30"]["status"] -eq "predicted" -and $fc["t45"]["status"] -eq "predicted") "[$runner] Case 10c: Crossed t15/t30/t45 checkpoints causally replayed & frozen"
        Assert-True ($fc["first_tool"]["status"] -eq "predicted") "[$runner] Case 10d: first_tool checkpoint frozen"
        Assert-True ($fc["t90"]["status"] -eq "completed_early") "[$runner] Case 10e: Unreached t90 checkpoint separated as completed_early"
    }

    # ----------------------------------------------------------------------
    # Case 11: Parallel Child Subagent Critical-Path max(main, max(child)+20s) + Server Seq + Hook Latency P50/P95
    # ----------------------------------------------------------------------
    Write-Host "`n==========================================================" -ForegroundColor Cyan
    Write-Host "Running Parallel Subagent Critical-Path & Hook Latency Benchmark" -ForegroundColor Cyan
    Write-Host "==========================================================" -ForegroundColor Cyan

    $benchDir = Join-Path $tmpBase "data_bench"
    $benchAgy = Join-Path $tmpBase "agy_bench"
    New-Item -ItemType Directory -Force -Path $benchDir, $benchAgy | Out-Null

    # Parent short task + Heavy child subagent linked by rootConversationId
    $null = Invoke-CollectorHook "csharp" $benchDir $benchAgy @{
        hookEventName = "PreInvocation"; conversationId = "root_main"; invocationNum = 0;
        modelName = "gemini-4-flash"; lastUserInput = "quick summary?"
    }
    $null = Invoke-CollectorHook "csharp" $benchDir $benchAgy @{
        hookEventName = "PreInvocation"; conversationId = "child_heavy"; rootConversationId = "root_main"; invocationNum = 0;
        modelName = "gemini-4-carbon-high"; lastUserInput = "analyze video.mp4 and debug frames"
    }
    $liveChild = Invoke-ServerLiveState "csharp" $benchDir $benchAgy "child_heavy"
    $liveRoot = Invoke-ServerLiveState "csharp" $benchDir $benchAgy "root_main"
    $childRem = [int]$liveChild["eta"]["etaPointSec"]
    $rootRem = [int]$liveRoot["eta"]["etaPointSec"]
    Assert-True ($rootRem -ge ($childRem + 18) -and $liveRoot["eta"]["mode"] -eq "parallel_critical_path") "Parallel Critical-Path: Root remaining (${rootRem}s) aggregates child remaining (${childRem}s) + 20s merge"
    Assert-True ([long]$liveRoot["_serverSeq"] -gt 0L) "Server monotonic _serverSeq attached for client stale-response rejection"

    # Hook Cold & Warm P50 / P95 Latency Benchmark (25 sequential calls)
    $latencies = New-Object System.Collections.Generic.List[double]
    for ($i = 0; $i -lt 25; $i++) {
        $m = Invoke-CollectorHook "csharp" $benchDir $benchAgy @{
            hookEventName = "PostToolUse"; conversationId = "root_main"; modelName = "gemini-4-carbon-high";
            toolCall = @{ id = "lat_$i"; name = "read_file"; args = @{ Path = "x.cs" } }
        }
        $latencies.Add($m.ElapsedMs)
    }
    $coldMs = [Math]::Round($latencies[0], 1)
    $warm = $latencies.GetRange(1, $latencies.Count - 1)
    $warm.Sort()
    $p50Ms = [Math]::Round($warm[[int]($warm.Count * 0.50)], 1)
    $p95Ms = [Math]::Round($warm[[int]($warm.Count * 0.95)], 1)
    Write-Host ("  [BENCHMARK] Hook Latency (eta-collector.exe): Cold={0}ms | Warm P50={1}ms | Warm P95={2}ms" -f $coldMs, $p50Ms, $p95Ms) -ForegroundColor Yellow

    Write-Host "`nALL P0 C# & PYTHON ISOLATION + PARITY TESTS PASSED!" -ForegroundColor Green
}
finally {
    Remove-Item -Recurse -Force $tmpBase -ErrorAction SilentlyContinue
}
