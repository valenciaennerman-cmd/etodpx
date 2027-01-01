@echo off
setlocal
cd /d "%~dp0"
if not exist "bin" mkdir "bin"
del /q "bin\etodpx-terminal.old.exe" >nul 2>nul
if exist "bin\etodpx-terminal.exe" ren "bin\etodpx-terminal.exe" "etodpx-terminal.old.exe" >nul 2>nul
"%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /codepage:65001 /target:exe /platform:x64 /unsafe+ /optimize+ /debug- ^
  /warn:3 /nowarn:1701,1702 ^
  /out:"bin\etodpx-terminal.exe" /win32icon:"assets\etodpx.ico" ^
  "src\AssemblyInfo.cs" "src\Config.cs" "src\engine\*.cs" "src\adblock\*.cs" "src\terminal\*.cs"
if errorlevel 1 (
  if exist "bin\etodpx-terminal.old.exe" if not exist "bin\etodpx-terminal.exe" ren "bin\etodpx-terminal.old.exe" "etodpx-terminal.exe"
  exit /b 1
)
del /q "bin\etodpx-terminal.old.exe" >nul 2>nul
for %%F in (adblock.txt allowlist.txt etodpx.conf hosts.txt) do (
  if not exist "bin\%%F" copy "%%F" "bin\%%F" >nul || exit /b 1
)
echo Terminal derlendi: bin\etodpx-terminal.exe
