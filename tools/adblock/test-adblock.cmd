@echo off
setlocal
cd /d "%~dp0..\.."
call build-terminal.cmd
if errorlevel 1 exit /b 1

echo.
echo [1/4] Faz 0 Temel C# Regresyon Testleri (58 kontrol)
"%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /codepage:65001 /target:exe /platform:x64 /optimize+ ^
  /resource:"tools\adblock\FakePolicy.ps1",Policy.ps1 ^
  /out:"bin\etodpx-adblock-test.exe" "src\adblock\*.cs" "tools\adblock\TestDns.cs"
if errorlevel 1 exit /b 1
"bin\etodpx-adblock-test.exe"
if errorlevel 1 exit /b 1

echo.
echo [2/4] Faz 0 Temel Ilke Regresyon Testleri (10 kontrol)
powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "tools\adblock\TestPolicy.ps1"
if errorlevel 1 exit /b 1

echo.
echo [3/4] Faz 2, 2.1 ve 2.2 Uretim Sertlestirme C# Test Paketi
"%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /codepage:65001 /target:exe /platform:x64 /optimize+ ^
  /out:"bin\etodpx-phase2-test.exe" "src\adblock\*.cs" "tools\adblock\TestTlsHelper.cs" "tools\adblock\TestPhase2.cs"
if errorlevel 1 exit /b 1
"bin\etodpx-phase2-test.exe"
if errorlevel 1 exit /b 1

echo.
echo [4/4] Eski NRPT Betik Regresyon Simulasyonlari
powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "tools\adblock\TestReliability.ps1"
if errorlevel 1 exit /b 1

exit /b 0
