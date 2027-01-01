@echo off
setlocal
cd /d "%~dp0..\.."
if not exist "bin" mkdir "bin"

echo.
echo   etodpx-soak-test derleniyor...
"%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /codepage:65001 /target:exe /platform:x64 /optimize+ ^
  /warn:3 /nowarn:1701,1702 ^
  /out:"bin\etodpx-soak-test.exe" "src\adblock\*.cs" "tools\adblock\TestTlsHelper.cs" "tools\adblock\TestSoak.cs"
if errorlevel 1 exit /b 1

"bin\etodpx-soak-test.exe" %*
if errorlevel 1 exit /b 1

exit /b 0
