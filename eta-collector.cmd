@echo off
setlocal
set "CSC=C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if exist "%CSC%" (
  if not exist "%~dp0bin" mkdir "%~dp0bin" >nul 2>nul
  if not exist "%~dp0bin\eta-collector.exe" (
    "%CSC%" /nologo /optimize+ /codepage:65001 /target:exe /r:System.Web.Extensions.dll /out:"%~dp0bin\eta-collector.exe" "%~dp0src\collector\Collector.cs" "%~dp0src\collector\SupervisedModel.cs" >nul 2>nul
  )
  if not exist "%~dp0bin\eta-mcp-server.exe" (
    "%CSC%" /nologo /optimize+ /codepage:65001 /target:exe /r:System.Web.Extensions.dll /out:"%~dp0bin\eta-mcp-server.exe" "%~dp0src\server\EtaMcpServer.cs" >nul 2>nul
  )
)
if exist "%~dp0bin\eta-collector.exe" (
  "%~dp0bin\eta-collector.exe"
  exit /b %ERRORLEVEL%
)
python3 --version >nul 2>nul
if %ERRORLEVEL% EQU 0 (
  python3 "%~dp0src\collector\collector.py"
  exit /b %ERRORLEVEL%
)
python --version >nul 2>nul
if %ERRORLEVEL% EQU 0 (
  python "%~dp0src\collector\collector.py"
  exit /b %ERRORLEVEL%
)
echo {}
