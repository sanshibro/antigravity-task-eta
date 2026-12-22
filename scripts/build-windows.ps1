$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
$binDir = Join-Path $repoRoot "bin"
New-Item -ItemType Directory -Force -Path $binDir | Out-Null

$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path $csc)) {
    throw "csc.exe not found at $csc"
}

Write-Host "Compiling bin\eta-collector.exe (Task ETA 2.0) ..."
& $csc /nologo /optimize+ /codepage:65001 /target:exe `
    /r:System.Web.Extensions.dll `
    /out:"$(Join-Path $binDir 'eta-collector.exe')" `
    "$(Join-Path $repoRoot 'src\shared\EtaCore.cs')" `
    "$(Join-Path $repoRoot 'src\shared\CorpusExtractor.cs')" `
    "$(Join-Path $repoRoot 'src\collector\Collector.cs')" `
    "$(Join-Path $repoRoot 'src\collector\SupervisedModel.cs')"
if ($LASTEXITCODE -ne 0) { throw "Collector build failed" }

Write-Host "Compiling bin\eta-mcp-server.exe (Task ETA 2.0) ..."
& $csc /nologo /optimize+ /codepage:65001 /target:exe `
    /r:System.Web.Extensions.dll `
    /out:"$(Join-Path $binDir 'eta-mcp-server.exe')" `
    "$(Join-Path $repoRoot 'src\shared\EtaCore.cs')" `
    "$(Join-Path $repoRoot 'src\server\EtaMcpServer.cs')"
if ($LASTEXITCODE -ne 0) { throw "EtaMcpServer build failed" }

Write-Host "Build succeeded!"
