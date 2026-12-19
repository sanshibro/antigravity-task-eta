@echo off
setlocal
if not exist "%~dp0bin\eta-collector.exe" (
  if exist "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe" (
    if not exist "%~dp0bin" mkdir "%~dp0bin" >nul 2>nul
    "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /optimize+ /codepage:65001 /target:exe /r:System.Web.Extensions.dll /out:"%~dp0bin\eta-collector.exe" "%~dp0src\collector\Collector.cs" >nul 2>nul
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
