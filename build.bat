@echo off
setlocal enabledelayedexpansion
cd /d "%~dp0"

set "FW=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319"
set "CSC=%FW%\csc.exe"
if not exist "%CSC%" (
  echo [ERROR] csc.exe not found: %CSC%
  exit /b 1
)

if not exist "assets\CodexQuotaAutopilot.ico" (
  echo [INFO] Icon missing, generating...
  python "assets\make_icon.py"
)

echo [INFO] Compiling standalone CodexQuotaAutopilot.exe (Pure CLI Edition) ...
"%CSC%" /nologo /optimize+ /target:winexe /win32icon:assets\CodexQuotaAutopilot.ico /out:CodexQuotaAutopilot.exe ^
  /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll ^
  /r:System.Xml.dll /r:System.Web.Extensions.dll /r:System.Security.dll ^
  src\*.cs
if errorlevel 1 (
  echo [ERROR] Compilation failed
  exit /b 1
)

set "PFX=%APPDATA%\CodexQuotaAutopilot\CodexQuotaAutopilot-signing.pfx"
set "SIGNTOOL=C:\Program Files (x86)\Windows Kits\10\bin\10.0.19041.0\x64\signtool.exe"
if exist "%PFX%" if exist "%SIGNTOOL%" if defined CQA_SIGN_PASSWORD (
  echo [INFO] Authenticode signing...
  "%SIGNTOOL%" sign /fd SHA256 /f "%PFX%" /p "%CQA_SIGN_PASSWORD%" CodexQuotaAutopilot.exe
  if errorlevel 1 echo [WARN] Signing failed, check certificate password
) else (
  echo [INFO] No local signing cert, signtool or CQA_SIGN_PASSWORD found, skipping signing
)

echo [OK] Build complete: %CD%\CodexQuotaAutopilot.exe
endlocal
