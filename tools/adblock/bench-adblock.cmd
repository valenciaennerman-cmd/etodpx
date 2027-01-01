@echo off
setlocal
cd /d "%~dp0..\.."
call build-terminal.cmd
if errorlevel 1 exit /b 1
"%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /codepage:65001 /target:exe /platform:x64 /optimize+ ^
  /out:"bin\etodpx-adblock-bench.exe" "src\adblock\*.cs" "tools\adblock\TestTlsHelper.cs" "tools\adblock\BenchAdBlock.cs"
if errorlevel 1 exit /b 1
"bin\etodpx-adblock-bench.exe"
if errorlevel 1 exit /b 1
exit /b 0
