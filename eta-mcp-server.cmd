@echo off
setlocal
if not exist "%~dp0bin\eta-mcp-server.exe" (
  if exist "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe" (
    if not exist "%~dp0bin" mkdir "%~dp0bin" >nul 2>nul
    "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /optimize+ /codepage:65001 /target:exe /r:System.Web.Extensions.dll /out:"%~dp0bin\eta-mcp-server.exe" "%~dp0src\server\EtaMcpServer.cs" >nul 2>nul
  )
)
if exist "%~dp0bin\eta-mcp-server.exe" (
  "%~dp0bin\eta-mcp-server.exe" %*
  exit /b %ERRORLEVEL%
)
python3 --version >nul 2>nul
if %ERRORLEVEL% EQU 0 (
  python3 "%~dp0src\server\eta_mcp_server.py" %*
  exit /b %ERRORLEVEL%
)
python --version >nul 2>nul
if %ERRORLEVEL% EQU 0 (
  python "%~dp0src\server\eta_mcp_server.py" %*
  exit /b %ERRORLEVEL%
)
exit /b 1
