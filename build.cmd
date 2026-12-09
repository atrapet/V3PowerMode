@echo off
cd /d "%~dp0"
if not exist bin mkdir bin
rem WinRing0 files are not redistributed: take them from Minisforum Space or from an existing V3PowerMode install
if exist "bin\WinRing0x64.sys" goto build
for %%D in ("C:\Program Files\Minisforum Space\resources\assets\dll" "C:\Program Files\V3PowerMode") do (
  if exist "%%~D\WinRing0x64.sys" (
    copy /y "%%~D\WinRing0x64.dll" bin\ >nul
    copy /y "%%~D\WinRing0x64.sys" bin\ >nul
    goto build
  )
)
echo WinRing0x64.sys not found: install Minisforum Space once, or copy WinRing0x64.dll/.sys into bin\
exit /b 1
:build
"%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:winexe /platform:x64 /optimize+ ^
  /win32manifest:app.manifest /out:bin\V3PowerMode.exe ^
  /r:System.Windows.Forms.dll /r:System.Drawing.dll V3PowerMode.cs || exit /b 1
echo Build OK: %~dp0bin\V3PowerMode.exe
