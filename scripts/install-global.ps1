$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
$targetDir = Join-Path $env:USERPROFILE ".gemini\config\plugins\task-eta"

Write-Host "1. Compiling native Windows binaries..."
& (Join-Path $PSScriptRoot "build-windows.ps1")

Write-Host "2. Installing plugin to global Antigravity directory: $targetDir ..."
New-Item -ItemType Directory -Force -Path $targetDir | Out-Null

$itemsToCopy = @(
    "plugin.json",
    "hooks.json",
    "mcp_config.json",
    "eta-collector",
    "eta-collector.cmd",
    "eta-mcp-server",
    "eta-mcp-server.cmd",
    "README.md",
    "LICENSE",
    "assets",
    "bin",
    "profiles",
    "rules",
    "skills",
    "src"
)

# Clean stale .old binaries from prior hot-upgrades if unlocked
Get-ChildItem (Join-Path $targetDir "bin") -Filter "*.old" -ErrorAction SilentlyContinue | ForEach-Object {
    Remove-Item $_.FullName -Force -ErrorAction SilentlyContinue
}

# Windows allows renaming a running .exe so a new version can be copied into place seamlessly
$liveServerExe = Join-Path $targetDir "bin\eta-mcp-server.exe"
if (Test-Path $liveServerExe) {
    $oldName = "eta-mcp-server.exe." + [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds() + ".old"
    try { Rename-Item -Path $liveServerExe -NewName $oldName -Force -ErrorAction Stop } catch { }
}

foreach ($item in $itemsToCopy) {
    $srcPath = Join-Path $repoRoot $item
    if (Test-Path $srcPath) {
        Copy-Item -Path $srcPath -Destination $targetDir -Recurse -Force
    }
}

# On Windows global install, write the concrete absolute .exe path so fork/exec never depends on ${PLUGIN_ROOT} string interpolation
$exePathJson = (Join-Path $targetDir "bin\eta-mcp-server.exe").Replace('\', '\\')
$winMcpConfig = @"
{
  "mcpServers": {
    "eta": {
      "command": "$exePathJson",
      "args": []
    }
  }
}
"@
[System.IO.File]::WriteAllText((Join-Path $targetDir "mcp_config.json"), $winMcpConfig, (New-Object System.Text.UTF8Encoding($false)))

Write-Host ""
Write-Host "Installed 'Task ETA & Progress Bar' to: $targetDir" -ForegroundColor Green
Write-Host "Next step: Restart Antigravity App (or click 'Restart to Update' at top-right) so 'Task ETA' appears under '... -> Plugins > Task ETA' and Left Sidebar 'Plugins -> Installed'." -ForegroundColor Cyan
