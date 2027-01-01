@echo off
rem etodpx - butun testler. GitHub'a push etmeden once bunu calistir.
rem
rem   1) Oz test            (yonetici gerekmez)
rem   2) AdBlocker          (izole, yonetici gerekmez)
rem   3) Yayin denetimi     (sifirdan klon derlemesi)
rem   4) Ag test paketi     (etodpx acik olmali)
setlocal
cd /d "%~dp0..\.."

set FAILED=0
set SKIPPED=0

echo.
echo ================================================================
echo   1/4  OZ TEST  -  motor mantigi, yonetici gerekmez
echo ================================================================
call "tools\selftest\build-selftest.cmd"
if errorlevel 1 set FAILED=1

echo.
echo ================================================================
echo   2/4  ADBLOCKER  -  yalnizca yerel ve izole testler
echo ================================================================
call "tools\adblock\test-adblock.cmd"
if errorlevel 1 set FAILED=1

echo.
echo ================================================================
echo   3/4  YAYIN DENETIMI  -  temiz klon sifirdan derleniyor
echo ================================================================
powershell -NoProfile -ExecutionPolicy Bypass -File "tools\test\verify-release.ps1"
if errorlevel 1 set FAILED=1

echo.
echo ================================================================
echo   4/4  AG TEST PAKETI  -  gercek baglantilar
echo ================================================================
tasklist /FI "IMAGENAME eq etodpx.exe" 2>nul | find /I "etodpx.exe" >nul
if errorlevel 1 (
  set SKIPPED=1
  echo.
  echo   ATLANDI: etodpx calismiyor.
  echo   Once etodpx.cmd ile baslat, sonra bu testi tekrar calistir.
  echo.
) else (
  powershell -NoProfile -ExecutionPolicy Bypass -File "tools\test\run-tests.ps1"
  if errorlevel 1 set FAILED=1
)

echo.
echo ================================================================
if "%FAILED%"=="1" (
  echo   BASARISIZ TEST VAR  -  yukariyi kontrol et
) else if "%SKIPPED%"=="1" (
  echo   EKSIK  -  canli ag testleri atlandi
) else (
  echo   HEPSI GECTI
)
echo ================================================================
echo.
pause
exit /b %FAILED%
