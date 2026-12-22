$ErrorActionPreference = "Stop"
[Console]::InputEncoding = [System.Text.UTF8Encoding]::new($false)
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
$OutputEncoding = [System.Text.UTF8Encoding]::new($false)
$repoRoot = Split-Path -Parent $PSScriptRoot
$tempData = Join-Path $env:TEMP ("antigravity-eta-test-" + [guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Force -Path $tempData | Out-Null
$env:PLUGIN_DATA = $tempData

try {
    Push-Location $repoRoot
    $collectorExe = Join-Path $repoRoot "bin\eta-collector.exe"
    $serverExe = Join-Path $repoRoot "bin\eta-mcp-server.exe"

    # 1. SessionStart
    $p1 = '{"conversationId":"conv-demo-01","hookEventName":"SessionStart","modelName":"gemini-4-carbon-high"}'
    $r1 = $p1 | & $collectorExe
    Write-Host "SessionStart -> $r1"

    # 2. PreToolUse (update_steps)
    $p2 = '{"conversationId":"conv-demo-01","hookEventName":"PreToolUse","modelName":"gemini-4-carbon-high","toolCall":{"id":"t1","name":"update_steps","args":{"steps":[{"title":"调研项目结构","status":"done"},{"title":"编写核心估算代码","status":"done"},{"title":"执行编译与集成测试","status":"in_progress"},{"title":"推送至 GitHub 仓库","status":"pending"}]}}}'
    $r2 = $p2 | & $collectorExe
    Write-Host "PreToolUse(update_steps) -> $r2"

    # 3. PostToolUse (mcp_cad_cad_gemcad_status)
    $p3 = '{"conversationId":"conv-demo-01","hookEventName":"PostToolUse","modelName":"gemini-4-carbon-high","toolCall":{"id":"t2","name":"mcp_cad_cad_gemcad_status","args":{}}}'
    $r3 = $p3 | & $collectorExe
    Write-Host "PostToolUse(plugin) -> $r3"

    # 4. PreInvocation (default V2 zero-intrusion -> "{}")
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $p4 = '{"conversationId":"conv-demo-01","hookEventName":"PreInvocation","invocationNum":2,"modelName":"gemini-4-carbon-high"}'
    $r4 = $p4 | & $collectorExe
    $sw.Stop()
    if ($r4.Trim() -ne "{}") { throw "Expected zero-intrusion {} on default PreInvocation, got: $r4" }
    Write-Host "PreInvocation ($($sw.ElapsedMilliseconds)ms, zero-intrusion) -> $r4"

    # 5. Test MCP Server stdio JSON-RPC
    $mcpInput = @(
        '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}',
        '{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"eta_get_live_state","arguments":{"conversationId":"conv-demo-01"}}}'
    ) -join "`n"
    $mcpOut = $mcpInput | & $serverExe --data-dir $tempData --plugin-root $repoRoot
    Write-Host "MCP Server responses:"
    $mcpOut | ForEach-Object { Write-Host $_ }
}
finally {
    Pop-Location
    Remove-Item -Recurse -Force $tempData -ErrorAction SilentlyContinue
}
