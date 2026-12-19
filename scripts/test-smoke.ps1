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

    # 1. SessionStart
    $p1 = '{"conversationId":"conv-demo-01","hookEventName":"SessionStart","modelName":"pro"}'
    $r1 = $p1 | cmd /c "eta-collector || ./eta-collector"
    Write-Host "SessionStart -> $r1"

    # 2. PreToolUse (update_steps)
    $p2 = '{"conversationId":"conv-demo-01","hookEventName":"PreToolUse","modelName":"pro","toolCall":{"id":"t1","name":"update_steps","args":{"steps":[{"title":"调研项目结构","status":"done"},{"title":"编写核心估算代码","status":"done"},{"title":"执行编译与集成测试","status":"in_progress"},{"title":"推送至 GitHub 仓库","status":"pending"}]}}}'
    $r2 = $p2 | cmd /c "eta-collector || ./eta-collector"
    Write-Host "PreToolUse(update_steps) -> $r2"

    # 3. PostToolUse (mcp_cad_cad_gemcad_status)
    $p3 = '{"conversationId":"conv-demo-01","hookEventName":"PostToolUse","modelName":"pro","toolCall":{"id":"t2","name":"mcp_cad_cad_gemcad_status","args":{}}}'
    $r3 = $p3 | cmd /c "eta-collector || ./eta-collector"
    Write-Host "PostToolUse(plugin) -> $r3"

    # 4. PreInvocation (invocationNum=2 -> should emit zero-token inline progress bar!)
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $p4 = '{"conversationId":"conv-demo-01","hookEventName":"PreInvocation","invocationNum":2,"modelName":"pro"}'
    $r4 = $p4 | cmd /c "eta-collector || ./eta-collector"
    $sw.Stop()
    Write-Host "PreInvocation ($($sw.ElapsedMilliseconds)ms) -> $r4"

    # 5. Test MCP Server stdio JSON-RPC
    $mcpInput = @(
        '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}',
        '{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"eta_get_live_state","arguments":{"conversationId":"conv-demo-01"}}}'
    ) -join "`n"
    $mcpOut = $mcpInput | & (Join-Path $repoRoot "bin\eta-mcp-server.exe") --data-dir $tempData --plugin-root $repoRoot
    Write-Host "MCP Server responses:"
    $mcpOut | ForEach-Object { Write-Host $_ }
}
finally {
    Pop-Location
    Remove-Item -Recurse -Force $tempData -ErrorAction SilentlyContinue
}
